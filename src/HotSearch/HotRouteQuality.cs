using System.Runtime.CompilerServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotSearch;

/// <summary>
/// Standalone search constants for <see cref="CombatSolver.HotSearch"/>.
/// Economic objective uses fixed-point centi-HP (<c>100 = 1.00 Persistent Post-Combat HP</c>) for exact integer determinism.
/// </summary>
internal static class HotSearchConstants
{
    public const int PotionMinimumHpSaved = PotionHpThresholds.DefaultStandard;
    public const int HpFixedScale = 100;
    public const int MaxHpGainWeightCenti = 200;       // 2.00 persistent HP per permanent +1 MaxHP (e.g. FruitJuice)
    public const int MaxHpLossWeightCenti = 100;       // 1.00 persistent HP per permanent -1 MaxHP
    public const int RunEndingPotionTieBreakCenti = 50;// 0.50 HP tie-break on Final Boss (potions expire after fight)
    public const int ReplacedPotionFloorCenti = 50;    // 0.50 HP floor after replacement credit (never waste for 0 gain)
    public const int MaxBeamWidth = 640;
    public const int MaximumSearchMaxDegreeOfParallelism = 16;
    public const int MinimumTurnLayerExpandedNodes = 500;
    public const int SetupValueHorizonTurns = 16;
    public const int ProgressUiIntervalMilliseconds = 200;
    public const int ProgressScalarIntervalMilliseconds = 90;
    public const decimal AmbergrisMinimumHpSavedFraction = PotionHpThresholds.AmbergrisMaxHpFraction;
}

/// <summary>
/// Compact pre-resolved relic counter target frozen once at root entry for zero-allocation evaluation.
/// Uses <c>0xFF</c> for <see cref="StateSlot"/> on <see cref="RelicCounterId.MeatOnTheBone"/>.
/// </summary>
internal readonly struct HotRelicTargetEntry
{
    public readonly RelicCounterId Id;
    public readonly byte StateSlot;
    public readonly byte Period;
    public readonly byte Min;
    public readonly byte Max;
    public readonly byte Priority;
    public readonly short HpAllowance;

    public HotRelicTargetEntry(
        RelicCounterId id,
        byte stateSlot,
        byte period,
        byte min,
        byte max,
        byte priority,
        short hpAllowance)
    {
        Id = id;
        StateSlot = stateSlot;
        Period = period;
        Min = min;
        Max = max;
        Priority = priority;
        HpAllowance = hpAllowance;
    }
}

/// <summary>
/// Precomputed root-invariant aggregate for one subset <c>S</c> of paid optional root potion slots
/// (cached once per root in <see cref="HotSearchPolicy.PaidSubsetTable"/> when
/// <see cref="HotSearchPolicy.PaidOptionalPotionCount"/> &lt;= <see cref="HotEconomicUpperBounds.ExactSubsetMaxPaidSlots"/>)
/// for zero-allocation exact joint subset evaluation on the L1/L2/L3 hot path.
/// </summary>
internal readonly struct HotPaidSubsetEntry
{
    public readonly long MinSpendCenti;
    public readonly long RootPercentHealHp;
    public readonly int FruitJuiceMaxHpGain;
    public readonly int AddedRegenStacks;
    public readonly byte PotionCount;
    public readonly byte PercentHealLocalMask;
    public readonly bool HasUnboundedOrUnknown;

    public HotPaidSubsetEntry(
        long minSpendCenti,
        long rootPercentHealHp,
        int fruitJuiceMaxHpGain,
        int addedRegenStacks,
        byte potionCount,
        byte percentHealLocalMask,
        bool hasUnboundedOrUnknown)
    {
        MinSpendCenti = minSpendCenti;
        RootPercentHealHp = rootPercentHealHp;
        FruitJuiceMaxHpGain = fruitJuiceMaxHpGain;
        AddedRegenStacks = addedRegenStacks;
        PotionCount = potionCount;
        PercentHealLocalMask = percentHealLocalMask;
        HasUnboundedOrUnknown = hasUnboundedOrUnknown;
    }
}

/// <summary>
/// Zero-allocation distilled search policy frozen once at root entry.
/// Single source of truth consumed by evaluator, potion policy, retention, incumbent pruning, and coordinator.
/// </summary>
internal readonly struct HotSearchPolicy
{
    public readonly SolverPotionPolicy ConfiguredPotionPolicy;
    public readonly SolverPotionPolicy EffectivePotionPolicy;
    public readonly PotionHpThresholds PotionThresholds;
    public readonly BossHpRelief EncounterBossHpRelief;
    public readonly BossHpRelief StrategicBossHpRelief;
    public readonly PostCombatRelicHealProfile PostCombatRelicHeal;
    public readonly SolverTheftPolicy? TheftPolicy;
    public readonly int StartTurnNumber;
    public readonly int InitialPlayerHp;
    public readonly int InitialPlayerMaxHp;
    public readonly int InitialEnemyCount;
    public readonly int InitialLiveDeckCount;
    public readonly int InitialUpgradedCardCount;
    public readonly bool HasRootUpgradeSource;
    public readonly int BattleHpLostSoFar;
    public readonly int BattlePotionsUsedSoFar;
    public readonly int AcceptableBattleHpLoss;
    public readonly int ReplacementHpCredit;
    public readonly int BaseReplacementCreditCenti;
    public readonly int MinimumRequiredPotionUses;
    public readonly int EarlyStopPotionUses;
    public readonly ushort ForcedPotionSlotMask;
    public readonly ushort DisabledPotionSlotMask;
    public readonly ushort AmbergrisSlotMask;
    public readonly ushort PaidOptionalSlotMask;
    public readonly ushort PaidHealPotionSlotMask;
    public readonly ushort PaidFruitJuiceSlotMask;
    public readonly ushort PaidEntropicBrewSlotMask;
    public readonly ushort PaidUnknownGenSlotMask;
    public readonly ushort PaidUnboundedHealSlotMask;
    public readonly ushort EntropicBrewSlotMask;
    public readonly ushort ZeroCostOptionalSlotMask;
    public readonly ushort RootRegenPotionSlotMask;
    public readonly ushort RegenPowerDefId;
    public readonly byte ForcedDirectiveCount;
    public readonly byte DisabledDirectiveCount;
    public readonly byte SearchablePotionCount;
    public readonly byte PaidOptionalPotionCount;
    public readonly byte ZeroCostOptionalPotionCount;
    public readonly byte RootPotionSlotCount;
    public readonly byte EmptyRootPotionSlots;
    public readonly byte PaidOptionalCompactCount;
    public readonly byte PaidPureNonHealCompactMask;
    public readonly uint PaidCompactSlotMap;
    public readonly HotPaidSubsetEntry[] PaidSubsetTable;
    public readonly int MinPaidOptionalRawHpCost;
    public readonly bool BeltFullAtRoot;
    public readonly int[] PotionCarryHp;
    public readonly ushort[] ForcedRootPotionDefs;
    public readonly int[] PaidSlotMinSpendCenti;
    public readonly byte[] PaidSlotHealKind;
    public readonly short[] PaidSlotHealParam;
    public readonly bool HasSozu;
    public readonly bool HasWhiteBeastStatue;
    public readonly bool HasOnPotionUsedRelic;
    public readonly bool HasPaelsTears;
    public readonly bool HasIceCream;
    public bool HasEnergyCarryoverRelic => HasPaelsTears || HasIceCream;
    public readonly bool HasAlchemizeInDeck;
    public readonly bool HasPaidHealPotion;
    public readonly bool HasPaidFruitJuice;
    public readonly bool HasPaidEntropicBrew;
    public readonly bool HasRenewablePotionShapedRock;
    public readonly bool CanGenerateRockAtTurnSetup;
    public readonly bool HasAnyHealOrUnknownGeneration;
    public readonly bool HasNonPotionHealOrUnknownGeneration;
    public readonly bool HasNonDeathSaveHealOrUnknown;
    public readonly bool HasNonPotionNonDeathSaveHealOrUnknown;
    public readonly bool HasNonPotionNonDeathSaveHeal;
    public readonly bool HasForcedOrZeroCostHealOrUnknownPotion;
    public readonly bool HasRootCombatGeneratedPotion;
    public readonly bool HasModifyHealAmountHook;
    public readonly bool HasPureGrowthTargets;
    public readonly bool HasPotentialGrowthUpside;
    public readonly bool CanSubtreeBecomeBounded;
    public readonly bool HasRelicTargets;
    public readonly bool HasCardPlayTargets;
    public readonly bool HasAnyStrategyTargets;
    public readonly bool HasGrowthTargets;
    public readonly bool HasBoundedGrowthTargets;
    public readonly bool HasMeatOnTheBoneTarget;
    public readonly int MaxNonMeatRelicCreditCenti;
    public readonly int MaxBoundedGrowthCreditCenti;
    public readonly ulong RelicTargetMask;
    public readonly byte FeedMaxHpPerKill;
    public readonly int? BrightestFlameEffectiveMaxHpLimit;
    /// <summary>
    /// 「保留卡牌随机数」里被设置为不打出的卡牌定义 ID。搜索枚举出牌选项时会直接跳过它们，
    /// 因此计划（包括全自动执行）永远不会主动打出这些牌。
    /// </summary>
    public readonly ushort[] NeverPlayCardDefIds;
    /// <summary>
    /// 「保留卡牌随机数」中开启「至少打出 x 次」的卡牌次数要求，固定对应
    /// Discovery / Abundance / Splash 三张牌的 <see cref="CombatHotState.RetainCardPlayCounts"/>。
    /// </summary>
    public readonly ushort[] RequiredCardPlayCounts;
    public readonly HotRelicTargetEntry[] RelicTargets;
    public readonly int[] RequiredGrowthCounts;
    public readonly bool CanStopAtHpTarget;
    public readonly bool IncludeTurnSetup;
    public readonly bool IsActEndingBoss;
    public readonly bool IsBossEncounter;
    public readonly ushort WaterfallGiantDefId;
    public readonly bool IsEliteEncounter;
    public readonly bool IsTheftEncounter;
    public readonly bool IgnoreLongTermRewards;
    public readonly GrowthValues EffectiveGrowthBudgets;
    public readonly int TranspositionEntryLimit;
    public readonly int MaxDegreeOfParallelism;
    public readonly int ForcedStrategicHpCost;
    public readonly byte ForcedAmbergrisCount;

    public HotSearchPolicy(
        CombatRootSnapshot root,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        HotRules rules,
        in CombatHotState rootState,
        short[] rootSlotStrategicCosts)
    {
        ConfiguredPotionPolicy = policy.PotionPolicy;
        EffectivePotionPolicy = policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            ? SolverPotionPolicy.Smart
            : policy.PotionPolicy == SolverPotionPolicy.RequireAtLeastOne && battleDamage.PotionsUsedSoFar > 0
                ? SolverPotionPolicy.Smart
                : policy.PotionPolicy;
        PotionThresholds = policy.PotionStrategy.Thresholds;

        EncounterBossHpRelief = root.BossHpRelief;
        StrategicBossHpRelief = HotRouteQuality.ResolveStrategicHpRelief(
            root.BossHpRelief,
            policy.ActTransitionBossHpStrategy,
            policy.FinalBossHpStrategy);
        PostCombatRelicHeal = root.PostCombatRelicHeal.HasAnyHeal
            ? root.PostCombatRelicHeal
            : new PostCombatRelicHealProfile(
                rules.PostCombatRelicUnconditionalHeal,
                rules.PostCombatRelicWoundedHeal,
                rules.PostCombatRelicWoundedHpPercent);

        TheftPolicy = policy.TheftPolicy;
        StartTurnNumber = root.StartTurnNumber;
        InitialPlayerHp = root.InitialPlayerHp;
        InitialPlayerMaxHp = root.InitialPlayerMaxHp;
        InitialEnemyCount = rootState.RosterCount;
        InitialLiveDeckCount = rootState.HandCount + rootState.DrawCount + rootState.DiscardCount;
        int initUpgraded = 0;
        bool hasUpgradeSource = false;
        for (int i = 0; i < rootState.HandCount; i++)
        {
            ref readonly HotCard c = ref rootState.Cards[i];
            if (c.CardDefId == 0 || c.CardDefId >= rules.Cards.Length)
                continue;
            HotCardDef d = rules.Cards[c.CardDefId];
            if (!hasUpgradeSource && IsRootUpgradeCard(d))
                hasUpgradeSource = true;
            if (c.UpgradeLevel > 0
                && (c.Flags & HotCardFlags.IsClone) == 0
                && d.Domain != HotCardDomain.Token
                && d.Type is not (CardType.Status or CardType.Curse))
            {
                initUpgraded += c.UpgradeLevel;
            }
        }
        int initPileEnd = rootState.DiscardStart + rootState.DiscardCount;
        for (int i = rootState.DrawStart; i < initPileEnd; i++)
        {
            ref readonly HotCard c = ref rootState.Cards[i];
            if (c.CardDefId == 0 || c.CardDefId >= rules.Cards.Length)
                continue;
            HotCardDef d = rules.Cards[c.CardDefId];
            if (!hasUpgradeSource && IsRootUpgradeCard(d))
                hasUpgradeSource = true;
            if (c.UpgradeLevel > 0
                && (c.Flags & HotCardFlags.IsClone) == 0
                && d.Domain != HotCardDomain.Token
                && d.Type is not (CardType.Status or CardType.Curse))
            {
                initUpgraded += c.UpgradeLevel;
            }
        }
        if (!hasUpgradeSource)
        {
            int pSlots = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);
            for (int p = 0; p < pSlots; p++)
            {
                ushort pDefId = rootState.Potions[p];
                if (pDefId != 0 && pDefId < rules.Potions.Length
                    && HotPotionPolicy.ResolvePotionId(rules.Potions[pDefId]) == HotCustomPotionId.BlessingOfTheForge)
                {
                    hasUpgradeSource = true;
                    break;
                }
            }
        }
        InitialUpgradedCardCount = initUpgraded;
        HasRootUpgradeSource = hasUpgradeSource;
        BattleHpLostSoFar = battleDamage.HpLostSoFar;
        BattlePotionsUsedSoFar = battleDamage.PotionsUsedSoFar;
        AcceptableBattleHpLoss = policy.AcceptableBattleHpLoss;
        HasRenewablePotionShapedRock = root.HasRenewablePotionShapedRock || rules.HasRenewablePotionShapedRock;
        HasRootCombatGeneratedPotion = rootState.CombatGeneratedPotionMask != 0;
        HasModifyHealAmountHook = (rootState.ActiveHookMask & (ulong)HotHookMask.ModifyHealAmount) != 0;
        IgnoreLongTermRewards = policy.IgnoreLongTermRewards;
        EffectiveGrowthBudgets = policy.EffectiveGrowthBudgets;

        HasPureGrowthTargets = !IgnoreLongTermRewards && policy.EffectiveHasGrowthTargets;
        if (HasPureGrowthTargets
            && policy.GrowthOpportunityTargets.IsBounded
            && policy.GrowthOpportunityTargets.RequiredRewards.Extras.IsEmpty)
        {
            GrowthValues req = policy.GrowthOpportunityTargets.RequiredRewards;
            GrowthValues b = EffectiveGrowthBudgets;
            HasBoundedGrowthTargets = true;
            RequiredGrowthCounts =
            [
                req.HandOfGreed,
                req.TheHunt,
                req.Feed,
                req.Royalties,
                req.Alchemize,
                req.GeneticAlgorithm,
                req.TheScythe,
                req.Goopy,
                req.ForbiddenGrimoire,
                req.MadScience,
                req.ShowOff,
            ];
            int boundedGrowthHp = req.HandOfGreed * b.HandOfGreed
                + req.TheHunt * b.TheHunt
                + req.Feed * b.Feed
                + req.Royalties * b.Royalties
                + req.GeneticAlgorithm * b.GeneticAlgorithm
                + req.TheScythe * b.TheScythe
                + req.Goopy * b.Goopy
                + req.ForbiddenGrimoire * b.ForbiddenGrimoire
                + req.MadScience * b.MadScience
                + req.ShowOff * b.ShowOff;
            MaxBoundedGrowthCreditCenti = Math.Max(0, boundedGrowthHp) * HotSearchConstants.HpFixedScale;
        }
        else
        {
            HasBoundedGrowthTargets = false;
            RequiredGrowthCounts = Array.Empty<int>();
            MaxBoundedGrowthCreditCenti = 0;
        }

        IReadOnlyList<RelicCounterTarget> policyRelicTargets = policy.RelicTargets;
        if (policyRelicTargets is { Count: > 0 })
        {
            HotRelicTargetEntry[] entries = new HotRelicTargetEntry[policyRelicTargets.Count];
            ulong targetMask = 0UL;
            bool hasMeat = false;
            int maxNonMeatRelicHp = 0;
            for (int i = 0; i < policyRelicTargets.Count; i++)
            {
                RelicCounterTarget t = policyRelicTargets[i];
                targetMask |= 1UL << (int)t.Id;
                byte stateSlot;
                if (t.Id == RelicCounterId.MeatOnTheBone)
                {
                    stateSlot = 0xFF;
                    hasMeat = true;
                }
                else
                {
                    stateSlot = rules.GetRelicStateSlot(MapToHotRelicId(t.Id));
                    if (t.HpAllowance > 0)
                        maxNonMeatRelicHp += t.HpAllowance;
                }

                entries[i] = new HotRelicTargetEntry(
                    id: t.Id,
                    stateSlot: stateSlot,
                    period: (byte)Math.Clamp(t.Period, 1, byte.MaxValue),
                    min: (byte)Math.Clamp(t.Minimum, 0, byte.MaxValue),
                    max: (byte)Math.Clamp(t.Maximum, 0, byte.MaxValue),
                    priority: (byte)Math.Clamp(t.Priority, 1, 3),
                    hpAllowance: (short)Math.Clamp(t.HpAllowance, short.MinValue, short.MaxValue));
            }

            RelicTargets = entries;
            RelicTargetMask = targetMask;
            HasRelicTargets = true;
            HasMeatOnTheBoneTarget = hasMeat;
            MaxNonMeatRelicCreditCenti = maxNonMeatRelicHp * HotSearchConstants.HpFixedScale;
        }
        else
        {
            RelicTargets = Array.Empty<HotRelicTargetEntry>();
            RelicTargetMask = 0UL;
            HasRelicTargets = false;
            HasMeatOnTheBoneTarget = false;
            MaxNonMeatRelicCreditCenti = 0;
        }

        HasCardPlayTargets = policy.RetainCardRandomnessRules.Any(static rule => rule.RequireMinPlays);
        HasAnyStrategyTargets = HasPureGrowthTargets || HasRelicTargets || HasCardPlayTargets;
        HasGrowthTargets = HasAnyStrategyTargets;
        CanStopAtHpTarget = policy.CanStopAtHpTarget;

        byte feedMaxHpPerKill = 3;
        ushort feedDefId = rules.GetCardDefId(HotCustomCardId.Feed);
        if (feedDefId != 0)
        {
            int totalCards = rootState.TotalCardCount;
            for (int i = 0; i < totalCards; i++)
            {
                ref readonly HotCard c = ref rootState.Cards[i];
                if (c.CardDefId == feedDefId && c.UpgradeLevel > 0)
                {
                    feedMaxHpPerKill = 4;
                    break;
                }
            }
        }
        FeedMaxHpPerKill = feedMaxHpPerKill;

        BrightestFlameEffectiveMaxHpLimit = policy.BrightestFlameMaxHpLossLimit.HasValue
            ? Math.Max(policy.BrightestFlameMaxHpLossLimit.Value, rootState.BrightestFlameMaxHpSpent)
            : null;

        List<ushort> neverPlayCardDefIds = [];
        foreach (RetainCardRandomnessRule rule in policy.RetainCardRandomnessRules)
        {
            if (!rule.NeverPlay)
                continue;
            ushort defId = rules.GetCardDefId(RetainCardRandomnessPolicy.ResolveHotCardId(rule.CardId));
            if (defId != 0 && !neverPlayCardDefIds.Contains(defId))
                neverPlayCardDefIds.Add(defId);
        }
        NeverPlayCardDefIds = [.. neverPlayCardDefIds];

        ushort[] requiredCardPlayCounts = new ushort[3];
        foreach (RetainCardRandomnessRule rule in policy.RetainCardRandomnessRules)
        {
            if (!rule.RequireMinPlays)
                continue;
            int cardIndex = RetainCardRandomnessPolicy.ResolveCardIndex(rule.CardId);
            if (cardIndex >= 0)
            {
                requiredCardPlayCounts[cardIndex] = (ushort)Math.Clamp(
                    rule.MinPlays,
                    RetainCardRandomnessPolicy.MinimumMinPlays,
                    Math.Min(RetainCardRandomnessPolicy.MaximumMinPlays, rule.MinPlays));
            }
        }
        RequiredCardPlayCounts = requiredCardPlayCounts[0] != 0
            || requiredCardPlayCounts[1] != 0
            || requiredCardPlayCounts[2] != 0
            ? requiredCardPlayCounts
            : [];

        IncludeTurnSetup = policy.IncludeTurnSetup;
        IsActEndingBoss = root.IsActEndingBoss;
        IsBossEncounter = rules.IsBossEncounter || root.IsActEndingBoss;
        WaterfallGiantDefId = rules.GetMonsterDefId(HotMonsterId.WaterfallGiant);
        IsEliteEncounter = rules.IsEliteEncounter;
        IsTheftEncounter = rules.IsTheftEncounter || policy.TheftPolicy != null;
        TranspositionEntryLimit = policy.TranspositionEntryLimit;
        MaxDegreeOfParallelism = Math.Clamp(policy.MaxDegreeOfParallelism, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);

        HasSozu = rules.HasRelic(HotRelicId.Sozu);
        HasWhiteBeastStatue = rules.HasRelic(HotRelicId.WhiteBeastStatue);
        HasOnPotionUsedRelic = rules.HasRelic(HotRelicId.ReptileTrinket) || rules.HasRelic(HotRelicId.BeltBuckle);
        HasPaelsTears = rules.HasRelic(HotRelicId.PaelsTears);
        HasIceCream = rules.HasRelic(HotRelicId.IceCream);
        RegenPowerDefId = rules.GetPowerDefId(HotPowerId.RegenPower);

        HotSubtreeCapabilityTable subtreeCaps = rules.SubtreeCapabilities;
        HotSubtreeHazardFlags rootSubtreeHazards = rules.HasRootSubtreeHazards
            ? (IgnoreLongTermRewards ? rules.RootSubtreeHazardsIgnoreGrowth : rules.RootSubtreeHazardsWithGrowth)
            : HotSubtreeReachability.ScanStateHazards(in rootState, root.HotRoot?.RootCold, rules, HasSozu, IgnoreLongTermRewards);

        bool rootSubtreeNonPotHazard = (rootSubtreeHazards & (HotSubtreeHazardFlags.NonPotionHealOrMaxHp
            | HotSubtreeHazardFlags.PotionGeneration
            | HotSubtreeHazardFlags.UnknownGeneration
            | HotSubtreeHazardFlags.ActiveRegenPower)) != 0;
        bool rootSubtreeGrowthHazard = (rootSubtreeHazards & HotSubtreeHazardFlags.GrowthUpside) != 0;
        if ((rootSubtreeHazards & HotSubtreeHazardFlags.ModifyHealHook) != 0)
            HasModifyHealAmountHook = true;

        bool refinedNonPotNonDsHealOrUnknown = rules.HasRootSubtreeHazards
            ? rootSubtreeNonPotHazard
            : (rules.HasNonPotionNonDeathSaveHealOrUnknown || rootSubtreeNonPotHazard);
        bool hasLizardTailOnlyHazard = rules.HasNonPotionHealOrUnknownGeneration && !rules.HasNonPotionNonDeathSaveHealOrUnknown;
        HasNonPotionNonDeathSaveHealOrUnknown = refinedNonPotNonDsHealOrUnknown;
        HasNonPotionHealOrUnknownGeneration = refinedNonPotNonDsHealOrUnknown || hasLizardTailOnlyHazard;
        HasNonPotionNonDeathSaveHeal = rules.HasRootSubtreeHazards
            ? (rootSubtreeHazards & (HotSubtreeHazardFlags.NonPotionHealOrMaxHp | HotSubtreeHazardFlags.PotionGeneration | HotSubtreeHazardFlags.ActiveRegenPower)) != 0
            : (rules.HasNonPotionNonDeathSaveHeal || (rootSubtreeHazards & (HotSubtreeHazardFlags.NonPotionHealOrMaxHp | HotSubtreeHazardFlags.PotionGeneration | HotSubtreeHazardFlags.ActiveRegenPower)) != 0);

        bool rootHasAlchemizeSource = rules.HasRootSubtreeHazards
            ? ((rootSubtreeHazards & HotSubtreeHazardFlags.PotionGeneration) != 0
                || (HasSozu && (rules.HasAlchemizeSource || root.PlayerCardIds.Contains("ALCHEMIZE"))))
            : (rules.HasAlchemizeSource || root.PlayerCardIds.Contains("ALCHEMIZE") || (rootSubtreeHazards & HotSubtreeHazardFlags.PotionGeneration) != 0);
        HasAlchemizeInDeck = rootHasAlchemizeSource;
        HasPotentialGrowthUpside = !IgnoreLongTermRewards
            && (HasPureGrowthTargets
                || rootSubtreeGrowthHazard
                || (!rules.HasRootSubtreeHazards && (rules.HasGrowthSource || HasAlchemizeInDeck)));

        int slotCount = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);
        RootPotionSlotCount = (byte)slotCount;
        int emptySlots = 0;
        bool anyPotionHealOrUnknown = false;
        bool anyNonDeathSavePotionHealOrUnknown = false;

        ushort forcedMask = 0;
        ushort disabledMask = 0;
        ushort ambergrisMask = 0;
        ushort paidOptionalMask = 0;
        ushort paidHealMask = 0;
        ushort paidFruitJuiceMask = 0;
        ushort paidEntropicMask = 0;
        ushort paidUnknownGenMask = 0;
        ushort paidUnboundedHealMask = 0;
        ushort entropicMask = 0;
        ushort zeroCostOptionalMask = 0;
        ushort rootRegenMask = 0;
        bool hasForcedOrZeroCostHealOrUnknown = false;
        int[] paidSlotMinSpendCenti = slotCount > 0 ? new int[HotLimits.MaxPotions] : Array.Empty<int>();
        byte[] paidSlotHealKind = slotCount > 0 ? new byte[HotLimits.MaxPotions] : Array.Empty<byte>();
        short[] paidSlotHealParam = slotCount > 0 ? new short[HotLimits.MaxPotions] : Array.Empty<short>();
        byte forcedCount = 0;
        byte disabledCount = 0;
        byte searchableCount = 0;
        byte paidOptionalCount = 0;
        byte zeroCostOptionalCount = 0;
        int minPaidOptionalRawCost = int.MaxValue;
        bool hasPaidHeal = false;
        bool hasPaidFruitJuice = false;
        bool hasPaidEntropicBrew = false;
        PotionCarryHp = new int[rules.Potions.Length];
        for (int i = 1; i < rules.Potions.Length; i++)
            PotionCarryHp[i] = HotPotionPolicy.ComputePotionDefCost(
                rules.Potions[i], HasRenewablePotionShapedRock, InitialPlayerMaxHp, PotionThresholds);
        ForcedRootPotionDefs = [];
        int forcedCost = 0;
        byte forcedAmbergris = 0;

        for (int slot = 0; slot < slotCount; slot++)
        {
            ushort defId = rootState.Potions[slot];
            if (defId == 0 || defId >= rules.Potions.Length)
            {
                emptySlots++;
                continue;
            }

            HotPotionDef pDef = rules.Potions[defId];
            HotCustomPotionId pId = HotPotionPolicy.ResolvePotionId(pDef);
            bool isGeneratorPotion = pDef.CanGenerateUnknown || HotSubtreeReachability.IsGeneratorPotionId(pId);
            bool potionUnknownGen = isGeneratorPotion
                && !subtreeCaps.IsPotionCardGenClean(defId, IgnoreLongTermRewards, HasSozu);
            if (pDef.CanHealPlayer || potionUnknownGen)
            {
                anyPotionHealOrUnknown = true;
                if (pId != HotCustomPotionId.FairyInABottle)
                    anyNonDeathSavePotionHealOrUnknown = true;
            }
            if (!HotPotionPolicy.IsDefCombatUsable(pDef))
                continue;

            searchableCount++;
            bool isAmbergris = pId == HotCustomPotionId.Ambergris;
            if (isAmbergris)
                ambergrisMask |= (ushort)(1 << slot);

            short slotCost = slot < rootSlotStrategicCosts.Length && rootSlotStrategicCosts[slot] >= 0
                ? rootSlotStrategicCosts[slot]
                : HotPotionPolicy.ComputePotionDefCost(pDef, HasRenewablePotionShapedRock, InitialPlayerMaxHp, PotionThresholds);

            SolverPotionDirective directive = policy.PotionStrategy.Resolve(slot, pDef.Entry);
            if (directive != SolverPotionDirective.Disabled && pId == HotCustomPotionId.RegenPotion)
                rootRegenMask |= (ushort)(1 << slot);
            if (directive == SolverPotionDirective.Force)
            {
                forcedMask |= (ushort)(1 << slot);
                forcedCount++;
                if (ForcedRootPotionDefs.Length == 0)
                    ForcedRootPotionDefs = new ushort[slotCount];
                ForcedRootPotionDefs[slot] = defId;
                forcedCost += PotionCarryHp[defId];
                if (isAmbergris)
                    forcedAmbergris++;
                if (pId == HotCustomPotionId.EntropicBrew)
                    entropicMask |= (ushort)(1 << slot);
                if ((pDef.CanHealPlayer && pId != HotCustomPotionId.FairyInABottle && pId != HotCustomPotionId.HeartOfIron)
                    || potionUnknownGen)
                {
                    hasForcedOrZeroCostHealOrUnknown = true;
                }
            }
            else if (directive == SolverPotionDirective.Disabled)
            {
                disabledMask |= (ushort)(1 << slot);
                disabledCount++;
            }
            else
            {
                // Optional Smart/Allow slot
                if (PotionValuationRegistry.HasZeroCarryValue(pId, pDef.Rarity))
                {
                    zeroCostOptionalCount++;
                    zeroCostOptionalMask |= (ushort)(1 << slot);
                    if ((pDef.CanHealPlayer && pId != HotCustomPotionId.FairyInABottle && pId != HotCustomPotionId.HeartOfIron)
                        || potionUnknownGen)
                    {
                        hasForcedOrZeroCostHealOrUnknown = true;
                    }
                }
                else
                {
                    ushort slotBit = (ushort)(1 << slot);
                    paidOptionalCount++;
                    paidOptionalMask |= slotBit;
                    if (slotCost < minPaidOptionalRawCost)
                        minPaidOptionalRawCost = slotCost;

                    int minRawSpend = slotCost;
                    if (pId == HotCustomPotionId.BloodPotion
                        && !PotionThresholds.TryGetOverride(pDef.Entry, out _))
                    {
                        minRawSpend = Math.Min(minRawSpend, 12);
                    }
                    paidSlotMinSpendCenti[slot] = EncounterBossHpRelief == BossHpRelief.RunEnding
                        ? HotSearchConstants.RunEndingPotionTieBreakCenti
                        : (int)Math.Min((long)Math.Max(0, minRawSpend) * HotSearchConstants.HpFixedScale, int.MaxValue);

                    if (potionUnknownGen)
                        paidUnknownGenMask |= slotBit;

                    if (pId == HotCustomPotionId.BloodPotion)
                    {
                        hasPaidHeal = true;
                        paidHealMask |= slotBit;
                        paidSlotHealKind[slot] = HotEconomicUpperBounds.HealKindBloodPotion;
                        paidSlotHealParam[slot] = (short)(pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 20);
                    }
                    else if (pId == HotCustomPotionId.Ambergris)
                    {
                        hasPaidHeal = true;
                        paidHealMask |= slotBit;
                        paidSlotHealKind[slot] = HotEconomicUpperBounds.HealKindAmbergris;
                        paidSlotHealParam[slot] = (short)(pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 50);
                    }
                    else if (pId == HotCustomPotionId.RegenPotion)
                    {
                        hasPaidHeal = true;
                        paidHealMask |= slotBit;
                        paidSlotHealKind[slot] = HotEconomicUpperBounds.HealKindRegenPotion;
                        paidSlotHealParam[slot] = (short)(pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 5);
                    }
                    else if (pId == HotCustomPotionId.FruitJuice)
                    {
                        hasPaidHeal = true;
                        paidHealMask |= slotBit;
                        paidSlotHealKind[slot] = HotEconomicUpperBounds.HealKindFruitJuice;
                        paidSlotHealParam[slot] = (short)(pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 5);
                    }
                    else if (pDef.CanHealPlayer && pId != HotCustomPotionId.HeartOfIron && pId != HotCustomPotionId.FairyInABottle)
                    {
                        hasPaidHeal = true;
                        paidHealMask |= slotBit;
                        paidUnboundedHealMask |= slotBit;
                    }

                    if (pId == HotCustomPotionId.FruitJuice)
                    {
                        hasPaidFruitJuice = true;
                        paidFruitJuiceMask |= slotBit;
                    }
                    if (pId == HotCustomPotionId.EntropicBrew)
                    {
                        hasPaidEntropicBrew = true;
                        paidEntropicMask |= slotBit;
                        entropicMask |= slotBit;
                    }
                }
            }
        }

        EmptyRootPotionSlots = (byte)emptySlots;
        CanGenerateRockAtTurnSetup = HasRenewablePotionShapedRock && !HasSozu && slotCount > 0 && emptySlots > 0
            && rootState.PlayerTurnNumber <= 1
            && (rootState.PlayerTurnNumber == 0 || (rootState.CombatFlags & HotCombatFlags.PendingTurnSetup) != 0);
        BeltFullAtRoot = slotCount > 0 && emptySlots == 0;

        int replacementHp = 0;
        if (!HasSozu && EncounterBossHpRelief != BossHpRelief.RunEnding && slotCount > 0)
        {
            PotionRewardOutlook outlook = root.PotionRewardOutlook;
            if (outlook.Enabled && !outlook.ProcureBlocked && outlook.Forecast == PotionRewardForecast.Drop)
            {
                replacementHp = outlook.ForecastPotionStrategicHpCost;
            }
            else if (!outlook.ProcureBlocked && HasWhiteBeastStatue
                && (!outlook.Enabled || outlook.Forecast == PotionRewardForecast.Unknown))
            {
                // White Beast Statue guarantees a post-combat potion drop with zero RNG peeking.
                replacementHp = PotionHpThresholds.DefaultStandard;
            }
        }

        ReplacementHpCredit = replacementHp;
        BaseReplacementCreditCenti = replacementHp * HotSearchConstants.HpFixedScale;

        HasAnyHealOrUnknownGeneration = HasNonPotionHealOrUnknownGeneration || anyPotionHealOrUnknown;
        HasNonDeathSaveHealOrUnknown = HasNonPotionNonDeathSaveHealOrUnknown || anyNonDeathSavePotionHealOrUnknown;

        ForcedPotionSlotMask = forcedMask;
        DisabledPotionSlotMask = disabledMask;
        AmbergrisSlotMask = ambergrisMask;
        PaidOptionalSlotMask = paidOptionalMask;
        PaidHealPotionSlotMask = paidHealMask;
        PaidFruitJuiceSlotMask = paidFruitJuiceMask;
        PaidEntropicBrewSlotMask = paidEntropicMask;
        PaidUnknownGenSlotMask = paidUnknownGenMask;
        PaidUnboundedHealSlotMask = paidUnboundedHealMask;
        EntropicBrewSlotMask = entropicMask;
        ZeroCostOptionalSlotMask = zeroCostOptionalMask;
        RootRegenPotionSlotMask = rootRegenMask;
        HasForcedOrZeroCostHealOrUnknownPotion = hasForcedOrZeroCostHealOrUnknown;
        PaidSlotMinSpendCenti = paidSlotMinSpendCenti;
        PaidSlotHealKind = paidSlotHealKind;
        PaidSlotHealParam = paidSlotHealParam;
        ForcedDirectiveCount = forcedCount;
        DisabledDirectiveCount = disabledCount;
        SearchablePotionCount = searchableCount;
        PaidOptionalPotionCount = paidOptionalCount;
        ZeroCostOptionalPotionCount = zeroCostOptionalCount;
        BuildPaidSubsetCache(
            paidOptionalMask,
            paidHealMask,
            paidUnknownGenMask,
            paidEntropicMask,
            paidUnboundedHealMask,
            HasModifyHealAmountHook,
            InitialPlayerMaxHp,
            paidSlotMinSpendCenti,
            paidSlotHealKind,
            paidSlotHealParam,
            out PaidOptionalCompactCount,
            out PaidPureNonHealCompactMask,
            out PaidCompactSlotMap,
            out PaidSubsetTable);
        MinPaidOptionalRawHpCost = paidOptionalCount > 0 ? minPaidOptionalRawCost : 0;
        HasPaidHealPotion = hasPaidHeal;
        HasPaidFruitJuice = hasPaidFruitJuice;
        HasPaidEntropicBrew = hasPaidEntropicBrew;
        ForcedStrategicHpCost = forcedCost;
        ForcedAmbergrisCount = forcedAmbergris;
        MinimumRequiredPotionUses = Math.Max(
            (int)forcedCount,
            EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne ? 1 : 0);
        EarlyStopPotionUses = policy.MinimumRequiredPotionUses(battleDamage.PotionsUsedSoFar);

        bool hasPermanentSubtreeBlocker = InitialPlayerMaxHp <= 0
            || forcedCount > 0
            || hasForcedOrZeroCostHealOrUnknown
            || HasPureGrowthTargets
            || ((entropicMask & forcedMask) != 0 && !HasSozu)
            || subtreeCaps.HasPermanentRelicBlocker(HasSozu, IgnoreLongTermRewards);
        bool rootZeroTrackBounded = InitialPlayerMaxHp > 0
            && !HasNonPotionNonDeathSaveHealOrUnknown
            && !hasForcedOrZeroCostHealOrUnknown
            && !HasPureGrowthTargets
            && !HasPotentialGrowthUpside
            && !HasRootCombatGeneratedPotion
            && !((HasAlchemizeInDeck || (entropicMask & forcedMask) != 0) && !HasSozu);
        CanSubtreeBecomeBounded = !hasPermanentSubtreeBlocker && !rootZeroTrackBounded;
    }

    internal HotSearchPolicy(
        HotRelicTargetEntry[]? relicTargets,
        GrowthValues effectiveGrowthBudgets,
        int[]? requiredGrowthCounts,
        PostCombatRelicHealProfile postCombatRelicHeal,
        int[]? potionCarryHp = null,
        ushort forcedPotionSlotMask = 0,
        ushort[]? forcedRootPotionDefs = null,
        PotionHpThresholds potionThresholds = default,
        ushort entropicBrewSlotMask = 0,
        SolverPotionPolicy effectivePotionPolicy = SolverPotionPolicy.Smart,
        bool hasSozu = false,
        int startTurnNumber = 1,
        int initialPlayerHp = 0,
        int initialPlayerMaxHp = 0,
        int initialEnemyCount = 0,
        int initialLiveDeckCount = 0,
        bool hasPaelsTears = false,
        bool hasIceCream = false,
        int maxDegreeOfParallelism = 1,
        int transpositionEntryLimit = 65_536)
    {
        this = default;
        NeverPlayCardDefIds = [];
        RequiredCardPlayCounts = [];
        EffectivePotionPolicy = effectivePotionPolicy;
        ConfiguredPotionPolicy = effectivePotionPolicy;
        PotionThresholds = potionThresholds;
        PostCombatRelicHeal = postCombatRelicHeal;
        EffectiveGrowthBudgets = effectiveGrowthBudgets;
        HasPureGrowthTargets = effectiveGrowthBudgets.IsEnabled || (requiredGrowthCounts is { Length: > 0 });
        HasPotentialGrowthUpside = HasPureGrowthTargets;
        HasBoundedGrowthTargets = requiredGrowthCounts is { Length: > 0 };
        RequiredGrowthCounts = requiredGrowthCounts ?? [];
        if (HasBoundedGrowthTargets && RequiredGrowthCounts.Length >= 11)
        {
            GrowthValues b = effectiveGrowthBudgets;
            int bgHp = RequiredGrowthCounts[0] * b.HandOfGreed
                + RequiredGrowthCounts[1] * b.TheHunt
                + RequiredGrowthCounts[2] * b.Feed
                + RequiredGrowthCounts[3] * b.Royalties
                + RequiredGrowthCounts[5] * b.GeneticAlgorithm
                + RequiredGrowthCounts[6] * b.TheScythe
                + RequiredGrowthCounts[7] * b.Goopy
                + RequiredGrowthCounts[8] * b.ForbiddenGrimoire
                + RequiredGrowthCounts[9] * b.MadScience
                + RequiredGrowthCounts[10] * b.ShowOff;
            MaxBoundedGrowthCreditCenti = Math.Max(0, bgHp) * HotSearchConstants.HpFixedScale;
        }
        RelicTargets = relicTargets ?? [];
        HasRelicTargets = RelicTargets.Length > 0;
        ulong relicMask = 0UL;
        bool hasMeat = false;
        int maxNonMeatRelicHp = 0;
        for (int i = 0; i < RelicTargets.Length; i++)
        {
            HotRelicTargetEntry t = RelicTargets[i];
            relicMask |= 1UL << (int)t.Id;
            if (t.Id == RelicCounterId.MeatOnTheBone)
                hasMeat = true;
            else if (t.HpAllowance > 0)
                maxNonMeatRelicHp += t.HpAllowance;
        }
        RelicTargetMask = relicMask;
        HasMeatOnTheBoneTarget = hasMeat;
        MaxNonMeatRelicCreditCenti = maxNonMeatRelicHp * HotSearchConstants.HpFixedScale;
        HasAnyStrategyTargets = HasPureGrowthTargets || HasRelicTargets;
        HasGrowthTargets = HasAnyStrategyTargets;
        PotionCarryHp = potionCarryHp ?? [];
        ForcedPotionSlotMask = forcedPotionSlotMask;
        ForcedRootPotionDefs = forcedRootPotionDefs ?? [];
        PaidSlotMinSpendCenti = [];
        PaidSlotHealKind = [];
        PaidSlotHealParam = [];
        PaidSubsetTable = [];
        ForcedDirectiveCount = (byte)System.Numerics.BitOperations.PopCount(forcedPotionSlotMask);
        EntropicBrewSlotMask = entropicBrewSlotMask;
        HasSozu = hasSozu;
        StartTurnNumber = startTurnNumber;
        InitialPlayerHp = initialPlayerHp;
        InitialPlayerMaxHp = initialPlayerMaxHp;
        InitialEnemyCount = initialEnemyCount;
        InitialLiveDeckCount = initialLiveDeckCount;
        HasPaelsTears = hasPaelsTears;
        HasIceCream = hasIceCream;
        MaxDegreeOfParallelism = Math.Clamp(maxDegreeOfParallelism, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);
        TranspositionEntryLimit = transpositionEntryLimit;
    }

    internal HotSearchPolicy(
        int initialPlayerHp,
        int initialPlayerMaxHp,
        PostCombatRelicHealProfile postCombatRelicHeal = default,
        SolverPotionPolicy effectivePotionPolicy = SolverPotionPolicy.Smart,
        SolverTheftPolicy theftPolicy = default,
        BossHpRelief strategicBossHpRelief = BossHpRelief.None,
        bool ignoreLongTermRewards = false,
        int acceptableBattleHpLoss = 0,
        bool canStopAtHpTarget = true,
        bool hasNonDeathSaveHealOrUnknown = false,
        bool hasNonPotionNonDeathSaveHealOrUnknown = false,
        bool hasForcedOrZeroCostHealOrUnknownPotion = false,
        bool hasRootCombatGeneratedPotion = false,
        bool hasModifyHealAmountHook = false,
        bool hasAlchemizeInDeck = false,
        bool hasSozu = false,
        byte emptyRootPotionSlots = 1,
        bool beltFullAtRoot = false,
        int replacementHpCredit = 0,
        ushort paidOptionalSlotMask = 0,
        ushort paidHealPotionSlotMask = 0,
        ushort paidFruitJuiceSlotMask = 0,
        ushort paidEntropicBrewSlotMask = 0,
        ushort paidUnknownGenSlotMask = 0,
        ushort paidUnboundedHealSlotMask = 0,
        byte zeroCostOptionalPotionCount = 0,
        ushort forcedPotionSlotMask = 0,
        int[]? paidSlotMinSpendCenti = null,
        byte[]? paidSlotHealKind = null,
        short[]? paidSlotHealParam = null,
        HotRelicTargetEntry[]? relicTargets = null,
        GrowthValues effectiveGrowthBudgets = default,
        int[]? requiredGrowthCounts = null,
        bool hasUnboundedPureGrowthTargets = false,
        int startTurnNumber = 1,
        int battleHpLostSoFar = 0,
        int battlePotionsUsedSoFar = 0,
        ushort regenPowerDefId = 0,
        bool hasPotentialGrowthUpside = false,
        ushort rootRegenPotionSlotMask = 0,
        int[]? potionCarryHp = null,
        ushort zeroCostOptionalSlotMask = 0,
        bool canSubtreeBecomeBounded = false,
        bool includeTurnSetup = false)
    {
        this = default;
        NeverPlayCardDefIds = [];
        RequiredCardPlayCounts = [];
        IncludeTurnSetup = includeTurnSetup;
        StartTurnNumber = startTurnNumber;
        InitialPlayerHp = initialPlayerHp;
        InitialPlayerMaxHp = initialPlayerMaxHp;
        BattleHpLostSoFar = battleHpLostSoFar;
        BattlePotionsUsedSoFar = battlePotionsUsedSoFar;
        AcceptableBattleHpLoss = acceptableBattleHpLoss;
        CanStopAtHpTarget = canStopAtHpTarget;
        PostCombatRelicHeal = postCombatRelicHeal;
        EffectivePotionPolicy = effectivePotionPolicy;
        ConfiguredPotionPolicy = effectivePotionPolicy;
        TheftPolicy = theftPolicy;
        StrategicBossHpRelief = strategicBossHpRelief;
        EncounterBossHpRelief = strategicBossHpRelief;
        IgnoreLongTermRewards = ignoreLongTermRewards;
        HasNonDeathSaveHealOrUnknown = hasNonDeathSaveHealOrUnknown;
        HasNonPotionNonDeathSaveHealOrUnknown = hasNonPotionNonDeathSaveHealOrUnknown;
        HasNonPotionNonDeathSaveHeal = hasNonPotionNonDeathSaveHealOrUnknown;
        HasAnyHealOrUnknownGeneration = hasNonDeathSaveHealOrUnknown;
        HasNonPotionHealOrUnknownGeneration = hasNonPotionNonDeathSaveHealOrUnknown;
        HasForcedOrZeroCostHealOrUnknownPotion = hasForcedOrZeroCostHealOrUnknownPotion;
        HasRootCombatGeneratedPotion = hasRootCombatGeneratedPotion;
        HasModifyHealAmountHook = hasModifyHealAmountHook;
        HasAlchemizeInDeck = hasAlchemizeInDeck;
        HasSozu = hasSozu;
        RegenPowerDefId = regenPowerDefId;
        EmptyRootPotionSlots = emptyRootPotionSlots;
        BeltFullAtRoot = beltFullAtRoot;
        ReplacementHpCredit = replacementHpCredit;
        BaseReplacementCreditCenti = replacementHpCredit * HotSearchConstants.HpFixedScale;
        PaidOptionalSlotMask = paidOptionalSlotMask;
        PaidOptionalPotionCount = (byte)System.Numerics.BitOperations.PopCount(paidOptionalSlotMask);
        PaidHealPotionSlotMask = paidHealPotionSlotMask;
        HasPaidHealPotion = paidHealPotionSlotMask != 0;
        PaidFruitJuiceSlotMask = paidFruitJuiceSlotMask;
        HasPaidFruitJuice = paidFruitJuiceSlotMask != 0;
        PaidEntropicBrewSlotMask = paidEntropicBrewSlotMask;
        HasPaidEntropicBrew = paidEntropicBrewSlotMask != 0;
        EntropicBrewSlotMask = paidEntropicBrewSlotMask;
        PaidUnknownGenSlotMask = paidUnknownGenSlotMask;
        PaidUnboundedHealSlotMask = paidUnboundedHealSlotMask;
        ZeroCostOptionalPotionCount = zeroCostOptionalPotionCount;
        ZeroCostOptionalSlotMask = zeroCostOptionalSlotMask;
        ForcedPotionSlotMask = forcedPotionSlotMask;
        ForcedDirectiveCount = (byte)System.Numerics.BitOperations.PopCount(forcedPotionSlotMask);
        PaidSlotMinSpendCenti = paidSlotMinSpendCenti ?? [];
        PaidSlotHealKind = paidSlotHealKind ?? [];
        PaidSlotHealParam = paidSlotHealParam ?? [];
        BuildPaidSubsetCache(
            PaidOptionalSlotMask,
            PaidHealPotionSlotMask,
            PaidUnknownGenSlotMask,
            PaidEntropicBrewSlotMask,
            PaidUnboundedHealSlotMask,
            HasModifyHealAmountHook,
            InitialPlayerMaxHp,
            PaidSlotMinSpendCenti,
            PaidSlotHealKind,
            PaidSlotHealParam,
            out PaidOptionalCompactCount,
            out PaidPureNonHealCompactMask,
            out PaidCompactSlotMap,
            out PaidSubsetTable);
        ushort derivedRegenMask = rootRegenPotionSlotMask;
        if (PaidSlotHealKind.Length > 0 && paidHealPotionSlotMask != 0)
        {
            uint rm = paidHealPotionSlotMask;
            while (rm != 0)
            {
                int slot = System.Numerics.BitOperations.TrailingZeroCount(rm);
                rm &= rm - 1;
                if ((uint)slot < (uint)PaidSlotHealKind.Length
                    && PaidSlotHealKind[slot] == HotEconomicUpperBounds.HealKindRegenPotion)
                {
                    derivedRegenMask |= (ushort)(1 << slot);
                }
            }
        }
        RootRegenPotionSlotMask = derivedRegenMask;
        if (PaidSlotMinSpendCenti.Length > 0 && paidOptionalSlotMask != 0)
        {
            int minRaw = int.MaxValue;
            uint m = paidOptionalSlotMask;
            while (m != 0)
            {
                int slot = System.Numerics.BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                if ((uint)slot < (uint)PaidSlotMinSpendCenti.Length)
                    minRaw = Math.Min(minRaw, PaidSlotMinSpendCenti[slot] / HotSearchConstants.HpFixedScale);
            }
            if (minRaw < int.MaxValue)
                MinPaidOptionalRawHpCost = minRaw;
        }
        PotionCarryHp = potionCarryHp ?? [];
        ForcedRootPotionDefs = [];
        EffectiveGrowthBudgets = effectiveGrowthBudgets;
        HasPureGrowthTargets = hasUnboundedPureGrowthTargets || effectiveGrowthBudgets.IsEnabled || (requiredGrowthCounts is { Length: > 0 });
        HasPotentialGrowthUpside = !ignoreLongTermRewards
            && (hasPotentialGrowthUpside || HasPureGrowthTargets || hasAlchemizeInDeck);
        CanSubtreeBecomeBounded = canSubtreeBecomeBounded;
        HasBoundedGrowthTargets = !hasUnboundedPureGrowthTargets && requiredGrowthCounts is { Length: > 0 };
        RequiredGrowthCounts = requiredGrowthCounts ?? [];
        if (HasBoundedGrowthTargets && RequiredGrowthCounts.Length >= 11)
        {
            GrowthValues b = effectiveGrowthBudgets;
            int bgHp = RequiredGrowthCounts[0] * b.HandOfGreed
                + RequiredGrowthCounts[1] * b.TheHunt
                + RequiredGrowthCounts[2] * b.Feed
                + RequiredGrowthCounts[3] * b.Royalties
                + RequiredGrowthCounts[5] * b.GeneticAlgorithm
                + RequiredGrowthCounts[6] * b.TheScythe
                + RequiredGrowthCounts[7] * b.Goopy
                + RequiredGrowthCounts[8] * b.ForbiddenGrimoire
                + RequiredGrowthCounts[9] * b.MadScience
                + RequiredGrowthCounts[10] * b.ShowOff;
            MaxBoundedGrowthCreditCenti = Math.Max(0, bgHp) * HotSearchConstants.HpFixedScale;
        }
        RelicTargets = relicTargets ?? [];
        HasRelicTargets = RelicTargets.Length > 0;
        ulong relicMask = 0UL;
        bool hasMeat = false;
        int maxNonMeatRelicHp = 0;
        for (int i = 0; i < RelicTargets.Length; i++)
        {
            HotRelicTargetEntry t = RelicTargets[i];
            relicMask |= 1UL << (int)t.Id;
            if (t.Id == RelicCounterId.MeatOnTheBone)
                hasMeat = true;
            else if (t.HpAllowance > 0)
                maxNonMeatRelicHp += t.HpAllowance;
        }
        RelicTargetMask = relicMask;
        HasMeatOnTheBoneTarget = hasMeat;
        MaxNonMeatRelicCreditCenti = maxNonMeatRelicHp * HotSearchConstants.HpFixedScale;
        HasAnyStrategyTargets = HasPureGrowthTargets || HasRelicTargets;
        HasGrowthTargets = HasAnyStrategyTargets;
        MinimumRequiredPotionUses = Math.Max((int)ForcedDirectiveCount, EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne ? 1 : 0);
        EarlyStopPotionUses = MinimumRequiredPotionUses;
    }

    internal HotSearchPolicy(in CombatHotState rootState, int transpositionEntryLimit = 16_384, int maxDegreeOfParallelism = 1)
    {
        this = default;
        NeverPlayCardDefIds = [];
        RequiredCardPlayCounts = [];
        ConfiguredPotionPolicy = SolverPotionPolicy.Disabled;
        EffectivePotionPolicy = SolverPotionPolicy.Disabled;
        StartTurnNumber = Math.Max(1, (int)rootState.PlayerTurnNumber);
        InitialPlayerHp = rootState.Player.CurrentHp;
        InitialPlayerMaxHp = rootState.Player.MaxHp;
        InitialEnemyCount = rootState.RosterCount;
        InitialLiveDeckCount = rootState.HandCount + rootState.DrawCount + rootState.DiscardCount;
        RequiredGrowthCounts = [];
        RelicTargets = [];
        PotionCarryHp = [];
        ForcedRootPotionDefs = [];
        PaidSlotMinSpendCenti = [];
        PaidSlotHealKind = [];
        PaidSlotHealParam = [];
        PaidSubsetTable = [];
        TranspositionEntryLimit = transpositionEntryLimit;
        MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism);
    }

    public int EconomicGrowthHp(int growthHp, int alchemizeCount)
        => IgnoreLongTermRewards ? 0 : growthHp - alchemizeCount * EffectiveGrowthBudgets.Alchemize;

    public bool HasForcedDirectives => ForcedDirectiveCount > 0;
    public bool HasForcedEntropicBrew => (EntropicBrewSlotMask & ForcedPotionSlotMask) != 0;
    public bool HasHardPotionConstraint => ForcedDirectiveCount > 0 || EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AllowsBrightestFlame(int spentAfterAction)
        => !BrightestFlameEffectiveMaxHpLimit.HasValue
            || spentAfterAction <= BrightestFlameEffectiveMaxHpLimit.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsNeverPlayCardDef(ushort cardDefId)
        => NeverPlayCardDefIds is { Length: > 0 }
            && NeverPlayCardDefIds.AsSpan().IndexOf(cardDefId) >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCardPlayTargetUnsatisfied(in CombatHotState state, HotCustomCardId cardId)
    {
        if (RequiredCardPlayCounts is not { Length: >= 3 })
            return false;
        int index = cardId switch
        {
            HotCustomCardId.Discovery => 0,
            HotCustomCardId.Abundance => 1,
            HotCustomCardId.Splash => 2,
            _ => -1,
        };
        return index >= 0
            && RequiredCardPlayCounts[index] != 0
            && state.RetainCardPlayCounts[index] < RequiredCardPlayCounts[index];
    }

    public bool EvaluateCardPlayTargets(
        in CombatHotState state,
        out int progress,
        out int totalPlays,
        out bool allSatisfied)
    {
        progress = 0;
        totalPlays = 0;
        allSatisfied = true;
        if (RequiredCardPlayCounts is not { Length: >= 3 })
            return true;
        for (int i = 0; i < 3; i++)
        {
            int required = RequiredCardPlayCounts[i];
            if (required == 0)
                continue;
            int count = state.RetainCardPlayCounts[i];
            totalPlays += count;
            progress += Math.Min(count, required);
            if (count < required)
                allSatisfied = false;
        }
        return allSatisfied;
    }

    public bool AreCardPlayTargetsSatisfied(in CombatHotState state)
        => EvaluateCardPlayTargets(in state, out _, out _, out bool allSatisfied) && allSatisfied;

    public bool WouldCardPlaySatisfyCardPlayTargets(in CombatHotState state, HotCustomCardId cardId)
    {
        if (RequiredCardPlayCounts is not { Length: >= 3 })
            return true;
        int playedIndex = cardId switch
        {
            HotCustomCardId.Discovery => 0,
            HotCustomCardId.Abundance => 1,
            HotCustomCardId.Splash => 2,
            _ => -1,
        };
        for (int i = 0; i < 3; i++)
        {
            int required = RequiredCardPlayCounts[i];
            if (required == 0)
                continue;
            int count = state.RetainCardPlayCounts[i] + (i == playedIndex ? 1 : 0);
            if (count < required)
                return false;
        }
        return true;
    }

    public bool EvaluateCardPlayTargets(
        ReadOnlySpan<int> counts,
        out int progress,
        out int totalPlays,
        out bool allSatisfied)
    {
        progress = 0;
        totalPlays = 0;
        allSatisfied = true;
        if (RequiredCardPlayCounts is not { Length: >= 3 })
            return true;
        for (int i = 0; i < 3; i++)
        {
            int required = RequiredCardPlayCounts[i];
            if (required == 0)
                continue;
            int count = i < counts.Length ? Math.Max(0, counts[i]) : 0;
            totalPlays += count;
            progress += Math.Min(count, required);
            if (count < required)
                allSatisfied = false;
        }
        return allSatisfied;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCardInRequiredTarget(string cardId)
    {
        if (RequiredCardPlayCounts is not { Length: >= 3 })
            return false;
        int index = RetainCardRandomnessPolicy.ResolveCardIndex(cardId);
        return index >= 0 && RequiredCardPlayCounts[index] != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AreAllRelicTargetsSatisfied(ushort satisfiedMask)
        => !HasRelicTargets || (((ulong)satisfiedMask & RelicTargetMask) == RelicTargetMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AreBoundedGrowthTargetsSatisfied(in CombatHotState state)
    {
        if (!HasPureGrowthTargets)
            return true;
        if (!HasBoundedGrowthTargets)
            return false;
        int[] required = RequiredGrowthCounts;
        for (int i = 0; i < 11; i++)
        {
            if (state.Growth[i] < required[i])
                return false;
        }
        return true;
    }

    public bool AreBoundedGrowthTargetsSatisfied(GrowthValues rewards)
    {
        if (!HasPureGrowthTargets)
            return true;
        if (!HasBoundedGrowthTargets)
            return false;
        int[] required = RequiredGrowthCounts;
        return rewards.HandOfGreed >= required[0]
            && rewards.TheHunt >= required[1]
            && rewards.Feed >= required[2]
            && rewards.Royalties >= required[3]
            && rewards.Alchemize >= required[4]
            && rewards.GeneticAlgorithm >= required[5]
            && rewards.TheScythe >= required[6]
            && rewards.Goopy >= required[7]
            && rewards.ForbiddenGrimoire >= required[8]
            && rewards.MadScience >= required[9]
            && rewards.ShowOff >= required[10];
    }

    private static void BuildPaidSubsetCache(
        ushort paidOptionalSlotMask,
        ushort paidHealPotionSlotMask,
        ushort paidUnknownGenSlotMask,
        ushort paidEntropicBrewSlotMask,
        ushort paidUnboundedHealSlotMask,
        bool hasModifyHealAmountHook,
        int initialPlayerMaxHp,
        int[] paidSlotMinSpendCenti,
        byte[] paidSlotHealKind,
        short[] paidSlotHealParam,
        out byte compactCount,
        out byte pureNonHealCompactMask,
        out uint compactSlotMap,
        out HotPaidSubsetEntry[] subsetTable)
    {
        compactCount = 0;
        pureNonHealCompactMask = 0;
        compactSlotMap = 0;
        subsetTable = Array.Empty<HotPaidSubsetEntry>();

        int slotCount = System.Numerics.BitOperations.PopCount(paidOptionalSlotMask);
        if (slotCount == 0
            || slotCount > HotEconomicUpperBounds.ExactSubsetMaxPaidSlots
            || paidSlotMinSpendCenti == null
            || paidSlotMinSpendCenti.Length == 0)
        {
            return;
        }

        Span<int> pureSlots = stackalloc int[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<int> pureSpends = stackalloc int[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<int> otherSlots = stackalloc int[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        int pureLen = 0;
        int otherLen = 0;

        ushort unboundedMask = (ushort)(paidUnknownGenSlotMask | paidEntropicBrewSlotMask | paidUnboundedHealSlotMask);
        uint scan = paidOptionalSlotMask;
        while (scan != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(scan);
            scan &= scan - 1;
            ushort bit = (ushort)(1 << slot);

            bool validSpend = (uint)slot < (uint)paidSlotMinSpendCenti.Length && paidSlotMinSpendCenti[slot] >= 0;
            byte kind = paidSlotHealKind != null && (uint)slot < (uint)paidSlotHealKind.Length
                ? paidSlotHealKind[slot]
                : HotEconomicUpperBounds.HealKindNone;
            bool isHealSlot = kind != HotEconomicUpperBounds.HealKindNone || (paidHealPotionSlotMask & bit) != 0;
            bool isPureNonHeal = validSpend && !isHealSlot && (unboundedMask & bit) == 0;

            if (isPureNonHeal)
            {
                int spend = paidSlotMinSpendCenti[slot];
                int pos = pureLen++;
                while (pos > 0 && pureSpends[pos - 1] > spend)
                {
                    pureSlots[pos] = pureSlots[pos - 1];
                    pureSpends[pos] = pureSpends[pos - 1];
                    pos--;
                }
                pureSlots[pos] = slot;
                pureSpends[pos] = spend;
            }
            else
            {
                otherSlots[otherLen++] = slot;
            }
        }

        Span<int> orderedSlots = stackalloc int[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<long> orderedSpend = stackalloc long[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<byte> orderedKind = stackalloc byte[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<long> orderedParam = stackalloc long[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];
        Span<bool> orderedUnbounded = stackalloc bool[HotEconomicUpperBounds.ExactSubsetMaxPaidSlots];

        int totalK = pureLen + otherLen;
        uint map = 0U;
        for (int i = 0; i < totalK; i++)
        {
            int slot = i < pureLen ? pureSlots[i] : otherSlots[i - pureLen];
            orderedSlots[i] = slot;
            map |= (uint)(slot & 0xF) << (i * 4);

            ushort bit = (ushort)(1 << slot);
            bool bad = (unboundedMask & bit) != 0
                || (uint)slot >= (uint)paidSlotMinSpendCenti.Length
                || paidSlotMinSpendCenti[slot] < 0;
            orderedSpend[i] = !bad ? paidSlotMinSpendCenti[slot] : 0L;

            byte kind = paidSlotHealKind != null && (uint)slot < (uint)paidSlotHealKind.Length
                ? paidSlotHealKind[slot]
                : HotEconomicUpperBounds.HealKindNone;
            if ((paidHealPotionSlotMask & bit) != 0 && kind == HotEconomicUpperBounds.HealKindNone)
                bad = true;

            long param = 0L;
            if (kind != HotEconomicUpperBounds.HealKindNone)
            {
                if (hasModifyHealAmountHook
                    || paidSlotHealParam == null
                    || (uint)slot >= (uint)paidSlotHealParam.Length
                    || kind is not (HotEconomicUpperBounds.HealKindBloodPotion
                        or HotEconomicUpperBounds.HealKindAmbergris
                        or HotEconomicUpperBounds.HealKindRegenPotion
                        or HotEconomicUpperBounds.HealKindFruitJuice))
                {
                    bad = true;
                }
                else
                {
                    param = Math.Max(0, (int)paidSlotHealParam[slot]);
                }
            }

            orderedKind[i] = kind;
            orderedParam[i] = param;
            orderedUnbounded[i] = bad;
        }

        int tableLen = 1 << totalK;
        HotPaidSubsetEntry[] table = new HotPaidSubsetEntry[tableLen];
        long rootMaxHpBase = Math.Max(1L, (long)initialPlayerMaxHp);

        for (int sub = 1; sub < tableLen; sub++)
        {
            long minSpendSum = 0L;
            int fjGain = 0;
            int regenStacks = 0;
            byte potionCount = 0;
            byte percentLocalMask = 0;
            bool hasUnbounded = false;

            uint m = (uint)sub;
            while (m != 0)
            {
                int ci = System.Numerics.BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                potionCount++;

                if (orderedUnbounded[ci])
                {
                    hasUnbounded = true;
                    continue;
                }

                minSpendSum += orderedSpend[ci];
                if (minSpendSum > int.MaxValue)
                    hasUnbounded = true;

                switch (orderedKind[ci])
                {
                    case HotEconomicUpperBounds.HealKindBloodPotion:
                    case HotEconomicUpperBounds.HealKindAmbergris:
                        percentLocalMask |= (byte)(1 << ci);
                        break;
                    case HotEconomicUpperBounds.HealKindRegenPotion:
                        regenStacks += (int)orderedParam[ci];
                        break;
                    case HotEconomicUpperBounds.HealKindFruitJuice:
                        fjGain += (int)orderedParam[ci];
                        break;
                }
            }

            long rootPercentHeal = 0L;
            if (!hasUnbounded && percentLocalMask != 0)
            {
                long rootMaxHpS = rootMaxHpBase + fjGain;
                uint pm = percentLocalMask;
                while (pm != 0)
                {
                    int ci = System.Numerics.BitOperations.TrailingZeroCount(pm);
                    pm &= pm - 1;
                    rootPercentHeal += (rootMaxHpS * orderedParam[ci]) / 100L;
                }
            }

            table[sub] = new HotPaidSubsetEntry(
                minSpendCenti: minSpendSum,
                rootPercentHealHp: rootPercentHeal,
                fruitJuiceMaxHpGain: fjGain,
                addedRegenStacks: regenStacks,
                potionCount: potionCount,
                percentHealLocalMask: percentLocalMask,
                hasUnboundedOrUnknown: hasUnbounded);
        }

        compactCount = (byte)totalK;
        pureNonHealCompactMask = (byte)((1 << pureLen) - 1);
        compactSlotMap = map;
        subsetTable = table;
    }

    private static bool IsRootUpgradeCard(HotCardDef def)
    {
        if (def.CardId is HotCustomCardId.Armaments or HotCustomCardId.Apotheosis)
            return true;
        string[] varNames = def.OrderedVarNames;
        if (varNames != null)
        {
            for (int i = 0; i < varNames.Length; i++)
            {
                string? vn = varNames[i];
                if (!string.IsNullOrEmpty(vn) && vn.Contains("Upgrade", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Zero-allocation relic counter evaluator matching <see cref="RelicCounterPolicy.Add"/> and legacy
    /// <see cref="RelicCounterEvaluation"/> semantics (modulo normalization, <c>JossPaper</c> reads
    /// <c>Current</c> only, <c>MeatOnTheBone</c> credits <see cref="RelicCounterEvaluation.HealingHpCredit"/>
    /// on victory only and never adds to <see cref="RelicCounterEvaluation.HpCredit"/> or
    /// <see cref="RelicCounterEvaluation.SatisfiedPriority"/>).
    /// </summary>
    public RelicCounterEvaluation EvaluateRelicCounters(in CombatHotState state, bool won)
    {
        HotRelicTargetEntry[] targets = RelicTargets;
        if (targets == null || targets.Length == 0)
            return default;

        ulong satisfiedMask = 0UL;
        ulong targetMask = 0UL;
        int hpCredit = 0;
        int healingHpCredit = 0;
        int distance = 0;
        int satisfiedPriority = 0;
        ulong counterValues = 0UL;
        ulong targetMinimums = 0UL;
        ulong targetMaximums = 0UL;

        int hp = state.Player.CurrentHp;
        int maxHp = state.Player.MaxHp;

        for (int i = 0; i < targets.Length; i++)
        {
            HotRelicTargetEntry t = targets[i];
            int idIdx = (int)t.Id;
            ulong bit = 1UL << idIdx;
            targetMask |= bit;

            int value;
            if (t.Id == RelicCounterId.MeatOnTheBone)
            {
                int woundedPct = PostCombatRelicHeal.WoundedHpPercent;
                value = hp > 0
                    && maxHp > 0
                    && woundedPct > 0
                    && (long)hp * 100L <= (long)maxHp * woundedPct
                    ? 1
                    : 0;
            }
            else if (t.StateSlot < state.RelicStateCount)
            {
                int raw = state.RelicStates[t.StateSlot].Current;
                int period = t.Period;
                int rem = raw % period;
                value = rem < 0 ? rem + period : rem;
            }
            else
            {
                value = 0;
            }

            bool satisfied = value >= t.Min && value <= t.Max;
            if (satisfied)
            {
                satisfiedMask |= bit;
                if (t.Id != RelicCounterId.MeatOnTheBone)
                {
                    hpCredit += t.HpAllowance;
                    satisfiedPriority += 1 << ((t.Priority - 1) * 4);
                }
                else if (won)
                {
                    int thresholdHeal = PostCombatRelicHeal.HealFor(hp, maxHp)
                        - PostCombatRelicHeal.MonotoneHealFor(hp, maxHp);
                    healingHpCredit = ActEndingBossPolicy.PersistentValueOfRecoveredHp(
                        thresholdHeal,
                        StrategicBossHpRelief);
                }
            }
            else
            {
                distance += value < t.Min
                    ? t.Min - value
                    : t.Period - value + t.Min;
            }

            int nibbleShift = idIdx * 4;
            ulong clearMask = ~(15UL << nibbleShift);
            counterValues = (counterValues & clearMask) | ((ulong)(value & 0xF) << nibbleShift);
            targetMinimums = (targetMinimums & clearMask) | ((ulong)(t.Min & 0xF) << nibbleShift);
            targetMaximums = (targetMaximums & clearMask) | ((ulong)(t.Max & 0xF) << nibbleShift);
        }

        return new RelicCounterEvaluation(satisfiedMask, targetMask, hpCredit, distance)
        {
            CounterValues = counterValues,
            SatisfiedPriority = satisfiedPriority,
            HealingHpCredit = healingHpCredit,
            TargetMinimums = targetMinimums,
            TargetMaximums = targetMaximums,
        };
    }

    private static HotRelicId MapToHotRelicId(RelicCounterId id) => id switch
    {
        RelicCounterId.HappyFlower => HotRelicId.HappyFlower,
        RelicCounterId.FakeHappyFlower => HotRelicId.FakeHappyFlower,
        RelicCounterId.Pendulum => HotRelicId.Pendulum,
        RelicCounterId.PollinousCore => HotRelicId.PollinousCore,
        RelicCounterId.PenNib => HotRelicId.PenNib,
        RelicCounterId.Nunchaku => HotRelicId.Nunchaku,
        RelicCounterId.TuningFork => HotRelicId.TuningFork,
        RelicCounterId.JossPaper => HotRelicId.JossPaper,
        RelicCounterId.IronClub => HotRelicId.IronClub,
        RelicCounterId.GalacticDust => HotRelicId.GalacticDust,
        RelicCounterId.MeatOnTheBone => HotRelicId.MeatOnTheBone,
        _ => HotRelicId.None,
    };

    /// <summary>
    /// Deterministic 64-bit fingerprint distinguishing full policy variants (including paid-potion availability
    /// used by defeat-scoring in rollouts).
    /// </summary>
    internal ulong ComputeCacheFingerprint(bool relaxRunEndingOngoingHp = false)
    {
        unchecked
        {
            ulong h = ComputeEvalCacheFingerprint(relaxRunEndingOngoingHp);
            h = (h ^ ((ulong)(uint)EffectivePotionPolicy
                | ((ulong)PaidOptionalPotionCount << 8)
                | ((ulong)PaidOptionalSlotMask << 16)
                | ((ulong)DisabledPotionSlotMask << 32))) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return h;
        }
    }

    /// <summary>
    /// Deterministic 64-bit fingerprint of ONLY the policy fields read by <see cref="HotEvaluator.EvaluateState"/>
    /// and ongoing rollout pilot execution (independent of <see cref="EffectivePotionPolicy"/> and optional paid-potion
    /// belt masks), enabling 100% bit-exact cross-sharing between no-paid and paid portfolio passes while isolating
    /// relaxed RunEnding ongoing-HP evaluation passes.
    /// </summary>
    internal ulong ComputeEvalCacheFingerprint(bool relaxRunEndingOngoingHp = false)
    {
        unchecked
        {
            bool effectiveRelax = relaxRunEndingOngoingHp && StrategicBossHpRelief == BossHpRelief.RunEnding;
            ulong h = 0x9E3779B97F4A7C15UL;
            h = (h ^ ((ulong)(uint)StrategicBossHpRelief
                | ((ulong)(uint)EncounterBossHpRelief << 4)
                | ((ulong)(uint)(TheftPolicy ?? 0) << 8)
                | ((ulong)(IgnoreLongTermRewards ? 1 : 0) << 16)
                | ((ulong)(HasPureGrowthTargets ? 1 : 0) << 17)
                | ((ulong)(HasRelicTargets ? 1 : 0) << 18)
                | ((ulong)(HasRootUpgradeSource ? 1 : 0) << 19)
                | ((ulong)(effectiveRelax ? 1 : 0) << 20)
                | ((ulong)(HasBoundedGrowthTargets ? 1 : 0) << 21)
                | ((ulong)(HasSozu ? 1 : 0) << 22)
                | ((ulong)(HasAlchemizeInDeck ? 1 : 0) << 23)
                | ((ulong)ForcedDirectiveCount << 24)
                | ((ulong)ForcedPotionSlotMask << 32)
                | ((ulong)(HasAnyHealOrUnknownGeneration ? 1 : 0) << 48)
                | ((ulong)FeedMaxHpPerKill << 56))) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ ((ulong)(uint)ForcedStrategicHpCost
                | ((ulong)(uint)InitialPlayerHp << 16)
                | ((ulong)(uint)InitialPlayerMaxHp << 32)
                | ((ulong)(uint)BattleHpLostSoFar << 48))) * 0x94D049BB133111EBUL;
            h = (h ^ ((ulong)(uint)(BrightestFlameEffectiveMaxHpLimit ?? -1)
                | ((ulong)(ushort)InitialUpgradedCardCount << 32)
                | ((ulong)(ushort)InitialLiveDeckCount << 48))) * 0xBF58476D1CE4E5B9UL;
            if (NeverPlayCardDefIds is { Length: > 0 })
            {
                for (int i = 0; i < NeverPlayCardDefIds.Length; i++)
                    h = (h ^ NeverPlayCardDefIds[i]) * 0x94D049BB133111EBUL;
            }
            if (RequiredCardPlayCounts is { Length: > 0 })
            {
                for (int i = 0; i < RequiredCardPlayCounts.Length; i++)
                    h = (h ^ ((ulong)RequiredCardPlayCounts[i] | ((ulong)(uint)i << 32))) * 0xBF58476D1CE4E5B9UL;
            }
            h = (h ^ ((ulong)(uint)InitialEnemyCount
                | ((ulong)WaterfallGiantDefId << 16)
                | ((ulong)(ushort)ReplacementHpCredit << 32)
                | ((ulong)EmptyRootPotionSlots << 48))) * 0x94D049BB133111EBUL;
            h = (h ^ ((ulong)(uint)PostCombatRelicHeal.UnconditionalHeal
                | ((ulong)(uint)PostCombatRelicHeal.WoundedHeal << 16)
                | ((ulong)(uint)PostCombatRelicHeal.WoundedHpPercent << 32)
                | ((ulong)(HasPaelsTears ? 1 : 0) << 48)
                | ((ulong)(HasIceCream ? 1 : 0) << 49))) * 0xBF58476D1CE4E5B9UL;

            if (ForcedPotionSlotMask != 0 && ForcedRootPotionDefs != null)
            {
                uint fMask = ForcedPotionSlotMask;
                while (fMask != 0)
                {
                    int slot = System.Numerics.BitOperations.TrailingZeroCount(fMask);
                    fMask &= fMask - 1;
                    ushort defId = (uint)slot < (uint)ForcedRootPotionDefs.Length ? ForcedRootPotionDefs[slot] : (ushort)0;
                    h = (h ^ ((ulong)defId | ((ulong)(uint)slot << 16))) * 0x94D049BB133111EBUL;
                }
            }

            ReadOnlySpan<KeyValuePair<string, int>> potionOverrides = PotionThresholds.Entries;
            for (int i = 0; i < potionOverrides.Length; i++)
            {
                string key = potionOverrides[i].Key;
                ulong keyHash = 0xCBF29CE484222325UL;
                for (int c = 0; c < key.Length; c++)
                    keyHash = (keyHash ^ key[c]) * 0x100000001B3UL;
                h = (h ^ keyHash) * 0x94D049BB133111EBUL;
                h = (h ^ (ulong)(uint)potionOverrides[i].Value) * 0xBF58476D1CE4E5B9UL;
            }

            if (!IgnoreLongTermRewards)
            {
                GrowthValues b = EffectiveGrowthBudgets;
                h = (h ^ ((ulong)(uint)b.HandOfGreed | ((ulong)(uint)b.TheHunt << 32))) * 0x94D049BB133111EBUL;
                h = (h ^ ((ulong)(uint)b.Feed | ((ulong)(uint)b.Royalties << 32))) * 0xBF58476D1CE4E5B9UL;
                h = (h ^ ((ulong)(uint)b.Alchemize | ((ulong)(uint)b.GeneticAlgorithm << 32))) * 0x94D049BB133111EBUL;
                h = (h ^ ((ulong)(uint)b.TheScythe | ((ulong)(uint)b.Goopy << 32))) * 0xBF58476D1CE4E5B9UL;
                h = (h ^ ((ulong)(uint)b.ForbiddenGrimoire | ((ulong)(uint)b.MadScience << 32))) * 0x94D049BB133111EBUL;
                h = (h ^ (ulong)(uint)b.ShowOff) * 0xBF58476D1CE4E5B9UL;
                ReadOnlySpan<KeyValuePair<string, int>> extras = b.Extras.Entries;
                for (int i = 0; i < extras.Length; i++)
                {
                    string key = extras[i].Key;
                    ulong keyHash = 0xCBF29CE484222325UL;
                    for (int c = 0; c < key.Length; c++)
                        keyHash = (keyHash ^ key[c]) * 0x100000001B3UL;
                    h = (h ^ keyHash) * 0x94D049BB133111EBUL;
                    h = (h ^ (ulong)(uint)extras[i].Value) * 0xBF58476D1CE4E5B9UL;
                }
            }

            if (HasBoundedGrowthTargets && RequiredGrowthCounts != null)
            {
                int[] req = RequiredGrowthCounts;
                for (int i = 0; i < req.Length; i++)
                    h = (h ^ ((ulong)(uint)req[i] | ((ulong)(uint)i << 32))) * 0x94D049BB133111EBUL;
            }

            if (HasRelicTargets && RelicTargets != null)
            {
                HotRelicTargetEntry[] targets = RelicTargets;
                for (int i = 0; i < targets.Length; i++)
                {
                    HotRelicTargetEntry t = targets[i];
                    ulong packed = (ulong)(uint)t.Id
                        | ((ulong)t.StateSlot << 8)
                        | ((ulong)t.Period << 16)
                        | ((ulong)t.Min << 24)
                        | ((ulong)t.Max << 32)
                        | ((ulong)t.Priority << 40)
                        | ((ulong)(ushort)t.HpAllowance << 48);
                    h = (h ^ packed) * 0xBF58476D1CE4E5B9UL;
                }
            }

            h ^= h >> 31;
            return h;
        }
    }
}

/// <summary>
/// Pure zero-allocation lexicographic route comparison key.
/// Primary 19-parameter shape stays compatible with <c>OfflineSearchHarness.QualityComparison</c>
/// while carrying exact fixed-point centi-HP values (<see cref="NetPersistentHpDeltaCenti"/>,
/// <see cref="NetPotionOpportunityCostCenti"/>) for internal unified economic ranking.
/// </summary>
internal readonly record struct HotRouteKey(
    bool Won,
    bool Survives,
    byte DeathSaveUseCount,
    int OutstandingStolen,
    bool ForfeitsGold,
    int StrategicHpDeficit,
    int OptionalPotionStrategicCost,
    int RawPotionStrategicCost,
    int GrowthHpCredit,
    int GrowthRewardCount,
    int CombatEndedTurn,
    int ProjectedBattleHpLost,
    int ProjectedBattlePotionCount,
    int ExplicitPotionCount,
    int PlayerHp,
    int EnemyHp,
    long Score,
    ushort PotionMask,
    byte AmbergrisCount)
{
    public bool HasCentiPrecision { get; init; }
    public int NetPersistentHpDeltaCenti { get; init; }
    public int NetPotionOpportunityCostCenti { get; init; }
    public byte OptionalPaidPotionCount { get; init; }
    public int EndPlayerMaxHp { get; init; }
    public ushort AlchemizeCount { get; init; }
    public byte EmptyPotionSlots { get; init; }
    public byte RouteTurn { get; init; }
    public bool IsEventDefeat { get; init; }
    public short RelicHpCredit { get; init; }
    public short RelicHealingHpCredit { get; init; }
    public ushort RelicSatisfiedMask { get; init; }
    public ushort RelicSatisfiedPriority { get; init; }
    public ushort RelicDistance { get; init; }
    public bool AllGrowthTargetsSatisfied { get; init; }
    public bool AllRelicTargetsSatisfied { get; init; }
    public bool AllCardPlayTargetsSatisfied { get; init; } = true;
    public int CardPlayTargetSum { get; init; }
    public int StrategyGoalHpCredit => GrowthHpCredit + RelicHpCredit;
    public int StrategicHpCredit => GrowthHpCredit + RelicHpCredit + RelicHealingHpCredit;
    public int StrategyGoalCount => GrowthRewardCount + RelicSatisfiedPriority;
    public bool AllStrategyTargetsSatisfied =>
        AllGrowthTargetsSatisfied && AllRelicTargetsSatisfied && AllCardPlayTargetsSatisfied;
}

/// <summary>
/// Standalone authoritative route quality evaluator and comparator built on ONE unified economic objective:
/// <c>V(route) = NetPersistentHpDeltaCenti - NetPotionOpportunityCostCenti</c> (in centi-HP).
/// </summary>
internal static class HotRouteQuality
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int EnemyHpForProgress(in HotEnemy enemy, ushort waterfallGiantDefId)
        => enemy.SteamPhase != 0
            || (enemy.Vital.MaxHp == HotMonsters.InfiniteHpSentinel && enemy.MonsterDefId == waterfallGiantDefId)
            ? 0
            : Math.Max(0, enemy.Vital.CurrentHp);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BossHpRelief ResolveStrategicHpRelief(
        BossHpRelief encounterHpRelief,
        BossHpStrategy actTransitionStrategy,
        BossHpStrategy finalBossStrategy)
        => encounterHpRelief switch
        {
            BossHpRelief.ActClearHeal when actTransitionStrategy == BossHpStrategy.MinimizeHpLoss
                => BossHpRelief.None,
            BossHpRelief.RunEnding when finalBossStrategy == BossHpStrategy.MinimizeHpLoss
                => BossHpRelief.None,
            _ => encounterHpRelief,
        };

    /// <summary>
    /// Returns the persistent post-combat HP weight per 1 raw HP in centi-HP:
    /// <c>100</c> (1.0x Normal/MinimizeHpLoss), <c>35</c> (0.35x ActClearHeal), <c>20</c> (0.20x RunEnding).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PersistentHpScale(BossHpRelief bossHpRelief)
        => bossHpRelief switch
        {
            BossHpRelief.ActClearHeal => 35,
            BossHpRelief.RunEnding => 20,
            _ => 100,
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RoundCentiToHp(int centi)
        => centi >= 0
            ? (int)(((long)centi + 50L) / HotSearchConstants.HpFixedScale)
            : -(int)((-(long)centi + 50L) / HotSearchConstants.HpFixedScale);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DeathSavePremium(int useCount, int rootMaxHp)
        => (int)Math.Min((long)Math.Max(0, useCount) * Math.Max(50L, (long)rootMaxHp), int.MaxValue);

    /// <summary>
    /// Single canonical persistent post-combat HP delta in centi-HP (<c>100 = 1.00 Persistent HP</c>).
    /// Normalizes ALL HP terms (damage blocked, healing, post-combat relic heal, MaxHP gain/loss, growth credit)
    /// into the exact same unit BEFORE combining. Higher is strictly better.
    /// Uses 64-bit intermediate arithmetic and saturates cleanly into <c>[int.MinValue + 1, int.MaxValue]</c>
    /// so extreme HP values never wrap across the signed <c>int</c> boundary.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ComputeNetPersistentHpDeltaCenti(
        int endPlayerHp,
        int postCombatMonotoneHeal,
        int initialPlayerHp,
        int endPlayerMaxHp,
        int initialPlayerMaxHp,
        int deathSaveHpRestored,
        int growthHpCredit,
        BossHpRelief bossHpRelief,
        bool ignoreLongTermRewards,
        int relicHpCredit = 0,
        int relicHealingHpCredit = 0,
        int feedMaxHpExcluded = 0,
        int deathSaveUseCount = -1,
        int potionInventoryCreditHp = 0)
    {
        long hpScale = PersistentHpScale(bossHpRelief);
        long deathSaveHp = Math.Max(0L, (long)deathSaveHpRestored);
        long rawHpDelta = (long)endPlayerHp + postCombatMonotoneHeal - deathSaveHp - initialPlayerHp;

        long maxHpGain = Math.Max(0L, (long)endPlayerMaxHp - initialPlayerMaxHp);
        long nonFeedMaxHpGain = Math.Max(0L, maxHpGain - Math.Max(0L, (long)feedMaxHpExcluded));
        long maxHpLoss = Math.Max(0L, (long)initialPlayerMaxHp - endPlayerMaxHp);

        long maxHpGainCreditCenti = (bossHpRelief != BossHpRelief.RunEnding && !ignoreLongTermRewards)
            ? nonFeedMaxHpGain * HotSearchConstants.MaxHpGainWeightCenti
            : 0L;
        long maxHpLossPenaltyCenti = bossHpRelief != BossHpRelief.RunEnding
            ? maxHpLoss * HotSearchConstants.MaxHpLossWeightCenti
            : 0L;
        int effectiveDeathSaves = deathSaveUseCount >= 0 ? deathSaveUseCount : (deathSaveHp > 0L ? 1 : 0);
        long deathSavePenaltyCenti = (long)Math.Max(0, effectiveDeathSaves)
            * Math.Max(50L, (long)initialPlayerMaxHp)
            * HotSearchConstants.HpFixedScale;

        long totalStrategicCredit = (long)growthHpCredit + relicHpCredit + relicHealingHpCredit + potionInventoryCreditHp;

        long totalCenti = rawHpDelta * hpScale
            + maxHpGainCreditCenti
            - maxHpLossPenaltyCenti
            + totalStrategicCredit * HotSearchConstants.HpFixedScale
            - deathSavePenaltyCenti;

        return (int)Math.Clamp(totalCenti, int.MinValue + 1L, int.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RankedPostCombatRelicHeal(
        PostCombatRelicHealProfile profile,
        bool completeVictory,
        int finalHp,
        int finalMaxHp)
        => completeVictory && finalHp > 0
            ? profile.MonotoneHealFor(finalHp, finalMaxHp)
            : 0;

    public static HotRouteKey Capture(in HotSearchNode node, in HotSearchPolicy policy)
    {
        bool allCardPlayTargetsSatisfied = !policy.HasCardPlayTargets || node.AllCardPlayTargetsSatisfied;
        bool rawWon = node.ActionCount > 0 && node.IsVictory;
        // 「至少打出 x 次」未满足前不会在胜利路线列表中提前结束战斗；
        // 但真正击杀全部敌人的终局仍按实际胜利记录，避免无解次数要求把胜利路线误报为失败。
        bool won = rawWon;
        bool survives = !node.IsDefeat && node.PlayerHp > 0;

        int endPlayerMaxHp = (int)Math.Clamp((long)policy.InitialPlayerMaxHp - node.PlayerMaxHpDelta, 1L, int.MaxValue);
        int postCombatHeal = RankedPostCombatRelicHeal(
            policy.PostCombatRelicHeal,
            won,
            node.PlayerHp,
            endPlayerMaxHp);

        int feedMaxHpExcluded = node.FeedCount * policy.FeedMaxHpPerKill;
        int netHpDeltaCenti = ComputeNetPersistentHpDeltaCenti(
            endPlayerHp: node.PlayerHp,
            postCombatMonotoneHeal: postCombatHeal,
            initialPlayerHp: policy.InitialPlayerHp,
            endPlayerMaxHp: endPlayerMaxHp,
            initialPlayerMaxHp: policy.InitialPlayerMaxHp,
            deathSaveHpRestored: node.DeathSaveHpRestored,
            growthHpCredit: policy.EconomicGrowthHp(node.GrowthHpCredit, node.AlchemizeCount),
            deathSaveUseCount: node.DeathSaveUseCount,
            potionInventoryCreditHp: node.PotionInventoryCreditHp,
            bossHpRelief: policy.StrategicBossHpRelief,
            ignoreLongTermRewards: policy.IgnoreLongTermRewards,
            relicHpCredit: node.RelicHpCredit,
            relicHealingHpCredit: node.RelicHealingHpCredit,
            feedMaxHpExcluded: feedMaxHpExcluded);

        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            node.PotionStrategicCost,
            node.OptionalPaidPotionCount,
            in policy);

        int strategicDeficitWholeHp = RoundCentiToHp(-netHpDeltaCenti);
        int optionalPotionWholeHp = netPotionCostCenti > 0
            ? Math.Max(1, RoundCentiToHp(netPotionCostCenti))
            : 0;

        return new HotRouteKey(
            Won: won,
            Survives: survives,
            DeathSaveUseCount: node.DeathSaveUseCount,
            OutstandingStolen: node.OutstandingStolen,
            ForfeitsGold: (node.Flags & HotNodeFlags.ForfeitsGold) != 0,
            StrategicHpDeficit: strategicDeficitWholeHp,
            OptionalPotionStrategicCost: optionalPotionWholeHp,
            RawPotionStrategicCost: node.PotionStrategicCost,
            GrowthHpCredit: node.GrowthHpCredit,
            GrowthRewardCount: node.GrowthRewardCount,
            CombatEndedTurn: won ? node.Turn : int.MaxValue,
            ProjectedBattleHpLost: policy.BattleHpLostSoFar + node.HpLost,
            ProjectedBattlePotionCount: policy.BattlePotionsUsedSoFar + node.PotionCount,
            ExplicitPotionCount: node.ExplicitPotionCount,
            PlayerHp: node.PlayerHp,
            EnemyHp: node.EnemyHp,
            Score: node.Score,
            PotionMask: node.PotionMask,
            AmbergrisCount: node.AmbergrisCount)
        {
            HasCentiPrecision = true,
            NetPersistentHpDeltaCenti = netHpDeltaCenti,
            NetPotionOpportunityCostCenti = netPotionCostCenti,
            OptionalPaidPotionCount = node.OptionalPaidPotionCount,
            EndPlayerMaxHp = endPlayerMaxHp,
            AlchemizeCount = node.AlchemizeCount,
            EmptyPotionSlots = node.EmptyPotionSlots,
            RouteTurn = node.Turn,
            IsEventDefeat = node.IsEventDefeat,
            RelicHpCredit = node.RelicHpCredit,
            RelicHealingHpCredit = node.RelicHealingHpCredit,
            RelicSatisfiedMask = node.RelicSatisfiedMask,
            RelicSatisfiedPriority = node.RelicSatisfiedPriority,
            RelicDistance = node.RelicDistance,
            AllGrowthTargetsSatisfied = !policy.HasPureGrowthTargets || node.AllGrowthTargetsSatisfied,
            AllRelicTargetsSatisfied = !policy.HasRelicTargets || node.AllRelicTargetsSatisfied,
            AllCardPlayTargetsSatisfied = allCardPlayTargetsSatisfied,
            CardPlayTargetSum = node.CardPlayTargetSum,
        };
    }

    /// <summary>
    /// Captures a comparable <see cref="HotRouteKey"/> directly from an already-materialized <see cref="SolverResult"/>.
    /// </summary>
    public static HotRouteKey FromSolverResult(SolverResult result, in HotSearchPolicy policy)
    {
        bool isEventDefeat = result.BoundaryReason == SearchBoundaryReason.EventDefeat
            || result.Snapshot.BoundaryReason == SearchBoundaryReason.EventDefeat;
        SolverSnapshot snap = result.Snapshot;

        RelicCounterEvaluation relics = snap.RelicCounters;
        short relicHpCredit = (short)Math.Clamp(relics.HpCredit, short.MinValue, short.MaxValue);
        short relicHealingHpCredit = (short)Math.Clamp(relics.HealingHpCredit, short.MinValue, short.MaxValue);
        ushort relicSatisfiedMask = (ushort)relics.SatisfiedMask;
        ushort relicSatisfiedPriority = (ushort)Math.Clamp(relics.SatisfiedPriority, 0, ushort.MaxValue);
        ushort relicDistance = (ushort)Math.Clamp(relics.Distance, 0, ushort.MaxValue);
        bool allRelicSatisfied = !policy.HasRelicTargets || policy.AreAllRelicTargetsSatisfied(relicSatisfiedMask);
        bool allGrowthSatisfied = !policy.HasPureGrowthTargets || policy.AreBoundedGrowthTargetsSatisfied(snap.GrowthRewards);
        int[] cardPlayCounts = snap.RetainCardPlayCounts;
        if (cardPlayCounts.Length < 3 && policy.HasCardPlayTargets)
        {
            int discovered = 0;
            int abundance = 0;
            int splash = 0;
            foreach (PlanAction action in result.BestNode.Actions)
            {
                if (action.Kind != PlanActionKind.PlayCard)
                    continue;
                switch (action.CardId)
                {
                    case RetainCardRandomnessPolicy.DiscoveryCardId:
                        discovered++;
                        break;
                    case RetainCardRandomnessPolicy.AbundanceCardId:
                        abundance++;
                        break;
                    case RetainCardRandomnessPolicy.SplashCardId:
                        splash++;
                        break;
                }
            }
            cardPlayCounts = [discovered, abundance, splash];
        }
        policy.EvaluateCardPlayTargets(
            cardPlayCounts.AsSpan(),
            out _,
            out int cardPlaySum,
            out bool allCardPlaySatisfied);

        if (result.ComparisonQuality is { } q)
        {
            int pureGrowthHpCredit = policy.IgnoreLongTermRewards ? 0 : snap.GrowthHpCredit;
            int pureGrowthRewardCount = policy.IgnoreLongTermRewards ? 0 : snap.GrowthRewards.Total;
            if (pureGrowthHpCredit == 0 && relicHpCredit == 0 && q.GrowthHpCredit != 0)
                pureGrowthHpCredit = q.GrowthHpCredit;
            if (pureGrowthRewardCount == 0 && relicSatisfiedPriority == 0 && q.GrowthRewardCount != 0)
                pureGrowthRewardCount = q.GrowthRewardCount;

            int netHpDeltaCentiFromQ = (int)Math.Clamp(-(long)q.StrategicHpDeficit * HotSearchConstants.HpFixedScale, int.MinValue + 1L, int.MaxValue);
            int potionCostCentiFromQ = (int)Math.Min((long)Math.Max(0, q.PotionStrategicCost) * HotSearchConstants.HpFixedScale, int.MaxValue);

            return new HotRouteKey(
                Won: q.Won && !isEventDefeat,
                Survives: q.Survives,
                DeathSaveUseCount: (byte)Math.Clamp(q.DeathSaveUseCount, 0, byte.MaxValue),
                OutstandingStolen: q.OutstandingStolenResource,
                ForfeitsGold: q.ForfeitsEncounterGold,
                StrategicHpDeficit: q.StrategicHpDeficit,
                OptionalPotionStrategicCost: q.PotionStrategicCost,
                RawPotionStrategicCost: q.PotionStrategicCost,
                GrowthHpCredit: pureGrowthHpCredit,
                GrowthRewardCount: pureGrowthRewardCount,
                CombatEndedTurn: (q.Won && !isEventDefeat ? q.CombatEndedTurn : null) ?? int.MaxValue,
                ProjectedBattleHpLost: q.ProjectedBattleHpLost,
                ProjectedBattlePotionCount: q.ProjectedBattlePotionCount,
                ExplicitPotionCount: result.ExplicitPotionCount,
                PlayerHp: snap.PlayerHp,
                EnemyHp: q.EnemyHp,
                Score: double.IsFinite(q.Score)
                    ? (long)Math.Clamp(q.Score, -1_000_000_000_000_000d, 1_000_000_000_000_000d)
                    : 0L,
                PotionMask: 0,
                AmbergrisCount: 0)
            {
                HasCentiPrecision = true,
                NetPersistentHpDeltaCenti = netHpDeltaCentiFromQ,
                NetPotionOpportunityCostCenti = potionCostCentiFromQ,
                OptionalPaidPotionCount = q.PotionStrategicCost > 0
                    ? (byte)Math.Clamp(result.ExplicitPotionCount, 0, byte.MaxValue)
                    : (byte)0,
                EndPlayerMaxHp = snap.PlayerMaxHp,
                RouteTurn = (byte)Math.Clamp(result.DeathTurn ?? result.CombatEndedTurn ?? snap.Turn, 0, byte.MaxValue),
                IsEventDefeat = isEventDefeat,
                RelicHpCredit = relicHpCredit,
                RelicHealingHpCredit = relicHealingHpCredit,
                RelicSatisfiedMask = relicSatisfiedMask,
                RelicSatisfiedPriority = relicSatisfiedPriority,
                RelicDistance = relicDistance,
                AllGrowthTargetsSatisfied = allGrowthSatisfied,
                AllRelicTargetsSatisfied = allRelicSatisfied,
                AllCardPlayTargetsSatisfied = allCardPlaySatisfied,
                CardPlayTargetSum = cardPlaySum,
            };
        }

        bool rawWon = snap.AllEnemiesDead && !snap.PlayerDead && !result.OnlyDeathRoutesFound && !isEventDefeat;
        bool won = rawWon;
        bool survives = !snap.PlayerDead && snap.PlayerHp > 0;
        int postCombatHeal = RankedPostCombatRelicHeal(
            policy.PostCombatRelicHeal,
            won,
            snap.PlayerHp,
            snap.PlayerMaxHp);
        int pureGrowthHp = policy.IgnoreLongTermRewards ? 0 : snap.GrowthHpCredit;
        int pureGrowthCount = policy.IgnoreLongTermRewards ? 0 : snap.GrowthRewards.Total;
        int snapFeedMaxHpExcluded = snap.GrowthRewards.Feed * policy.FeedMaxHpPerKill;
        int netHpDeltaCenti = ComputeNetPersistentHpDeltaCenti(
            endPlayerHp: snap.PlayerHp,
            postCombatMonotoneHeal: postCombatHeal,
            initialPlayerHp: policy.InitialPlayerHp,
            endPlayerMaxHp: snap.PlayerMaxHp,
            initialPlayerMaxHp: policy.InitialPlayerMaxHp,
            deathSaveHpRestored: snap.DeathSaveHpRestored,
            growthHpCredit: policy.EconomicGrowthHp(pureGrowthHp, snap.GrowthRewards.Alchemize),
            deathSaveUseCount: snap.ProjectedDeathSaveUseCount,
            potionInventoryCreditHp: snap.PotionInventoryCreditHp,
            bossHpRelief: policy.StrategicBossHpRelief,
            ignoreLongTermRewards: policy.IgnoreLongTermRewards,
            relicHpCredit: relicHpCredit,
            relicHealingHpCredit: relicHealingHpCredit,
            feedMaxHpExcluded: snapFeedMaxHpExcluded);

        int potionCostCenti = (int)Math.Min((long)Math.Max(0, result.PotionHpRequired) * HotSearchConstants.HpFixedScale, int.MaxValue);

        return new HotRouteKey(
            Won: won,
            Survives: survives,
            DeathSaveUseCount: (byte)Math.Clamp(snap.ProjectedDeathSaveUseCount, 0, byte.MaxValue),
            OutstandingStolen: snap.OutstandingStolenResource,
            ForfeitsGold: snap.ForfeitsEncounterGold,
            StrategicHpDeficit: RoundCentiToHp(-netHpDeltaCenti),
            OptionalPotionStrategicCost: result.PotionHpRequired,
            RawPotionStrategicCost: result.PotionHpRequired,
            GrowthHpCredit: pureGrowthHp,
            GrowthRewardCount: pureGrowthCount,
            CombatEndedTurn: won ? result.CombatEndedTurn ?? int.MaxValue : int.MaxValue,
            ProjectedBattleHpLost: result.ProjectedBattleHpLost,
            ProjectedBattlePotionCount: result.BattlePotionsUsedSoFar + result.PotionCount,
            ExplicitPotionCount: result.ExplicitPotionCount,
            PlayerHp: snap.PlayerHp,
            EnemyHp: snap.EnemyHp,
            Score: double.IsFinite(result.BestNode.Score)
                ? (long)Math.Clamp(result.BestNode.Score, -1_000_000_000_000_000d, 1_000_000_000_000_000d)
                : 0L,
            PotionMask: 0,
            AmbergrisCount: 0)
        {
            HasCentiPrecision = true,
            NetPersistentHpDeltaCenti = netHpDeltaCenti,
            NetPotionOpportunityCostCenti = potionCostCenti,
            OptionalPaidPotionCount = result.PotionHpRequired > 0
                ? (byte)Math.Clamp(result.ExplicitPotionCount, 0, byte.MaxValue)
                : (byte)0,
            EndPlayerMaxHp = snap.PlayerMaxHp,
            RouteTurn = (byte)Math.Clamp(result.DeathTurn ?? result.CombatEndedTurn ?? snap.Turn, 0, byte.MaxValue),
            IsEventDefeat = isEventDefeat,
            RelicHpCredit = relicHpCredit,
            RelicHealingHpCredit = relicHealingHpCredit,
            RelicSatisfiedMask = relicSatisfiedMask,
            RelicSatisfiedPriority = relicSatisfiedPriority,
            RelicDistance = relicDistance,
            AllGrowthTargetsSatisfied = allGrowthSatisfied,
            AllRelicTargetsSatisfied = allRelicSatisfied,
            AllCardPlayTargetsSatisfied = allCardPlaySatisfied,
            CardPlayTargetSum = cardPlaySum,
        };
    }

    /// <summary>
    /// Compares two routes under the single unified lexicographic objective:
    /// <c>(Won, Survives, -DeathSaveCount, -TheftLoss, NetPersistentHpDelta - NetPotionOpportunityCost, NetPersistentHpDelta, Growth, RawHpLost, Potions, Turn, EnemyHp, Score)</c>
    /// (with defeat-only routes ranked by optional paid potion cost/count ASC when <paramref name="includeOptionalPotionCost"/> is enabled, then <c>(EnemyHp ASC, RouteTurn DESC, Score DESC)</c>).
    /// Returns negative if <paramref name="a"/> is better than <paramref name="b"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Compare(
        in HotRouteKey a,
        in HotRouteKey b,
        in HotSearchPolicy policy,
        bool includeOptionalPotionCost = true)
    {
        if (policy.HasCardPlayTargets)
        {
            // 「至少打出 x 次」：优先满足条件的生还路线；若没有，则满足条件优先于未满足，
            // 仍未满足时按开启该选项的所有牌打出次数之和从高到低兜底。
            bool aSatisfiedSurvives = a.AllCardPlayTargetsSatisfied && a.Survives;
            bool bSatisfiedSurvives = b.AllCardPlayTargetsSatisfied && b.Survives;
            int targetCmp = bSatisfiedSurvives.CompareTo(aSatisfiedSurvives);
            if (targetCmp != 0)
                return targetCmp;
            if (!aSatisfiedSurvives)
            {
                targetCmp = b.AllCardPlayTargetsSatisfied.CompareTo(a.AllCardPlayTargetsSatisfied);
                if (targetCmp != 0)
                    return targetCmp;
                targetCmp = b.CardPlayTargetSum.CompareTo(a.CardPlayTargetSum);
                if (targetCmp != 0)
                    return targetCmp;
            }
        }

        // 1. Victory > Non-victory
        int cmp = b.Won.CompareTo(a.Won);
        if (cmp != 0)
            return cmp;

        // 2. Survival > Death
        cmp = b.Survives.CompareTo(a.Survives);
        if (cmp != 0)
            return cmp;

        // 3. Preserve one-shot death saves (Lizard Tail / Fairy)
        cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0)
            return cmp;

        // 4. Theft recovery (PreserveResources mode)
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources)
        {
            cmp = a.OutstandingStolen.CompareTo(b.OutstandingStolen);
            if (cmp != 0)
                return cmp;
            cmp = a.ForfeitsGold.CompareTo(b.ForfeitsGold);
            if (cmp != 0)
                return cmp;
        }

        // Defeat-only routes: hopeless unwinnable fights must never burn optional paid potions just to shave enemy HP
        // (Phase B still freely uses potions whenever they achieve survival or victory in Steps 1-2 above).
        // Rank by lower paid-potion cost/count first, then lower remaining enemy HP, longer survival turn, and higher score.
        if (!a.Won && !a.Survives && !b.Won && !b.Survives)
        {
            if (includeOptionalPotionCost)
            {
                if (a.HasCentiPrecision && b.HasCentiPrecision)
                {
                    cmp = a.NetPotionOpportunityCostCenti.CompareTo(b.NetPotionOpportunityCostCenti);
                    if (cmp != 0)
                        return cmp;

                    cmp = a.OptionalPaidPotionCount.CompareTo(b.OptionalPaidPotionCount);
                    if (cmp != 0)
                        return cmp;
                }
                else
                {
                    cmp = a.OptionalPotionStrategicCost.CompareTo(b.OptionalPotionStrategicCost);
                    if (cmp != 0)
                        return cmp;
                }
            }

            cmp = a.EnemyHp.CompareTo(b.EnemyHp);
            if (cmp != 0)
                return cmp;

            cmp = b.RouteTurn.CompareTo(a.RouteTurn);
            if (cmp != 0)
                return cmp;

            return b.Score.CompareTo(a.Score);
        }

        // 5. Unified persistent-HP economic value V = NetPersistentHpDelta - NetPotionOpportunityCost
        if (a.HasCentiPrecision && b.HasCentiPrecision)
        {
            if (includeOptionalPotionCost)
            {
                long aV = (long)a.NetPersistentHpDeltaCenti - a.NetPotionOpportunityCostCenti;
                long bV = (long)b.NetPersistentHpDeltaCenti - b.NetPotionOpportunityCostCenti;
                cmp = bV.CompareTo(aV);
                if (cmp != 0)
                    return cmp;
            }

            // Tie-break on exact NetPersistentHpDelta (higher ending HP wins when HpGain == PotionCost!)
            cmp = b.NetPersistentHpDeltaCenti.CompareTo(a.NetPersistentHpDeltaCenti);
            if (cmp != 0)
                return cmp;
        }
        else
        {
            if (includeOptionalPotionCost)
            {
                long aCost = (long)a.StrategicHpDeficit + a.OptionalPotionStrategicCost;
                long bCost = (long)b.StrategicHpDeficit + b.OptionalPotionStrategicCost;
                cmp = aCost.CompareTo(bCost);
                if (cmp != 0)
                    return cmp;
            }

            cmp = a.StrategicHpDeficit.CompareTo(b.StrategicHpDeficit);
            if (cmp != 0)
                return cmp;
        }

        // 6. Strategy goal credit & realized reward/priority count (excludes MeatOnTheBone HealingHpCredit)
        cmp = b.StrategyGoalHpCredit.CompareTo(a.StrategyGoalHpCredit);
        if (cmp != 0)
            return cmp;

        cmp = b.StrategyGoalCount.CompareTo(a.StrategyGoalCount);
        if (cmp != 0)
            return cmp;

        // 7. Lower raw projected battle HP loss on equal persistent HP
        cmp = a.ProjectedBattleHpLost.CompareTo(b.ProjectedBattleHpLost);
        if (cmp != 0)
            return cmp;

        // 8. Fewer potions used (prevents wasting 0-cost/free potions for 0 gain)
        cmp = a.ProjectedBattlePotionCount.CompareTo(b.ProjectedBattlePotionCount);
        if (cmp != 0)
            return cmp;

        // 9. Faster victory turn
        cmp = a.CombatEndedTurn.CompareTo(b.CombatEndedTurn);
        if (cmp != 0)
            return cmp;

        // 10. Lower remaining enemy HP (for non-victory fallbacks)
        cmp = a.EnemyHp.CompareTo(b.EnemyHp);
        if (cmp != 0)
            return cmp;

        // 11. Higher heuristic score
        return b.Score.CompareTo(a.Score);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBetter(
        in HotRouteKey candidate,
        in HotRouteKey current,
        in HotSearchPolicy policy,
        bool includeOptionalPotionCost = true)
        => Compare(in candidate, in current, in policy, includeOptionalPotionCost) < 0;

    internal static bool IsBetterAcrossMembers(in HotRouteKey candidate, in HotRouteKey current, in HotSearchPolicy policy)
    {
        HotRouteKey candidateQuality = candidate with { Score = 0 };
        HotRouteKey currentQuality = current with { Score = 0 };
        return IsBetter(in candidateQuality, in currentQuality, in policy, includeOptionalPotionCost: true);
    }

    /// <summary>
    /// Checks whether a complete victory meets the configured zero/acceptable HP loss stop target
    /// with no paid optional potions spent (0-cost Token/Rock/Generated potions are allowed in Stage 1)
    /// and all active growth/relic strategy targets satisfied.
    /// When <see cref="HotSearchPolicy.AcceptableBattleHpLoss"/> is <c>0</c>, evaluates exact persistent
    /// economic optimality against <see cref="HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling"/>
    /// (incorporating <see cref="PostCombatRelicHealProfile"/> full-HP capping while refusing to stop
    /// prematurely when wounded headroom, in-combat healing, unknown generation, or full-belt drop upside remain).
    /// </summary>
    public static bool MeetsVictoryStopTarget(in HotRouteKey key, in HotSearchPolicy policy)
        => policy.CanStopAtHpTarget
            && key.Won
            && key.Survives
            && key.DeathSaveUseCount == 0
            && (policy.TheftPolicy != SolverTheftPolicy.PreserveResources
                || (key.OutstandingStolen == 0 && !key.ForfeitsGold))
            && (key.PotionMask & policy.ForcedPotionSlotMask) == policy.ForcedPotionSlotMask
            && key.OptionalPaidPotionCount == 0
            && (policy.EffectivePotionPolicy != SolverPotionPolicy.RequireAtLeastOne
                || key.ExplicitPotionCount >= policy.MinimumRequiredPotionUses)
            && key.AllStrategyTargetsSatisfied
            && (policy.AcceptableBattleHpLoss > 0
                ? key.ProjectedBattleHpLost <= policy.AcceptableBattleHpLoss
                : HotEconomicUpperBounds.MeetsStaticZeroPaidCeiling(in key, in policy));

    /// <summary>
    /// Converts a <see cref="HotRouteKey"/> into the UI/Coordinator <see cref="SolverInterimResult"/> contract.
    /// </summary>
    public static SolverInterimResult ToInterimResult(in HotRouteKey key, in HotSearchPolicy policy)
        => new(
            Won: key.Won,
            OutstandingStolenResource: key.OutstandingStolen,
            ProjectedBattleHpLost: key.ProjectedBattleHpLost,
            StrategicHpDeficit: key.StrategicHpDeficit,
            PotionStrategicCost: key.OptionalPotionStrategicCost,
            ProjectedBattlePotionCount: key.ProjectedBattlePotionCount,
            EnemyHp: key.EnemyHp,
            Score: key.Score,
            CombatEndedTurn: key.Won ? key.CombatEndedTurn : null)
        {
            TheftPolicy = policy.TheftPolicy,
            ForfeitsEncounterGold = key.ForfeitsGold,
            Survives = key.Survives,
            DeathSaveUseCount = key.DeathSaveUseCount,
            GrowthHpCredit = key.StrategyGoalHpCredit,
            GrowthRewardCount = key.StrategyGoalCount,
            OptionalPaidPotionCount = key.OptionalPaidPotionCount,
            PlayerHp = key.PlayerHp,
            EndPlayerMaxHp = key.EndPlayerMaxHp,
            RouteTurn = key.RouteTurn,
            OnlyDeathRoutesFound = !key.Survives,
        };
}

/// <summary>
/// Zero-allocation provable lexicographic upper bound for a single potion track (<c>ZeroPaid</c> or <c>Paid</c>)
/// expressed in <see cref="HotRouteQuality"/>'s exact centi-HP units and certified tie-break lower bounds
/// (<see cref="MinProjectedBattleHpLost"/>, <see cref="MinProjectedBattlePotions"/>,
/// <see cref="MinCombatEndedTurn"/>, <see cref="MinEnemyHp"/>, <see cref="MaxVictoryScore"/>).
/// <c>IsBounded == false</c> represents <c>+infinity</c> (safe fallback when unbounded heal/growth/generation exists);
/// <c>IsBounded == true &amp;&amp; MaxValueCenti == long.MinValue</c> represents a provably dead/infeasible track.
/// </summary>
internal readonly struct HotTrackUpperBound
{
    public readonly bool IsBounded;
    public readonly long MaxValueCenti;
    public readonly int MaxNetHpDeltaCenti;
    public readonly bool RequiresAllTargets;
    public readonly bool HasUnboundedGrowthUpside;
    public readonly int MinProjectedBattleHpLost;
    public readonly int MinProjectedBattlePotions;
    public readonly int MinCombatEndedTurn;
    public readonly int MinEnemyHp;
    public readonly long MaxVictoryScore;

    public bool IsDead => IsBounded && MaxValueCenti == long.MinValue;

    public static HotTrackUpperBound Unbounded => new(
        isBounded: false,
        maxValueCenti: long.MaxValue,
        maxNetHpDeltaCenti: int.MaxValue,
        requiresAllTargets: false,
        hasUnboundedGrowthUpside: true,
        minProjectedBattleHpLost: 0,
        minProjectedBattlePotions: 0,
        minCombatEndedTurn: 0,
        minEnemyHp: 0,
        maxVictoryScore: long.MaxValue);

    public static HotTrackUpperBound Dead => new(
        isBounded: true,
        maxValueCenti: long.MinValue,
        maxNetHpDeltaCenti: int.MinValue,
        requiresAllTargets: false,
        hasUnboundedGrowthUpside: false,
        minProjectedBattleHpLost: int.MaxValue,
        minProjectedBattlePotions: int.MaxValue,
        minCombatEndedTurn: int.MaxValue,
        minEnemyHp: int.MaxValue,
        maxVictoryScore: long.MinValue);

    public HotTrackUpperBound(
        bool isBounded,
        long maxValueCenti,
        int maxNetHpDeltaCenti,
        bool requiresAllTargets = false,
        bool hasUnboundedGrowthUpside = false,
        int minProjectedBattleHpLost = 0,
        int minProjectedBattlePotions = 0,
        int minCombatEndedTurn = 0,
        int minEnemyHp = 0,
        long maxVictoryScore = long.MaxValue)
    {
        IsBounded = isBounded;
        MaxValueCenti = maxValueCenti;
        MaxNetHpDeltaCenti = maxNetHpDeltaCenti;
        RequiresAllTargets = requiresAllTargets;
        HasUnboundedGrowthUpside = hasUnboundedGrowthUpside;
        MinProjectedBattleHpLost = minProjectedBattleHpLost;
        MinProjectedBattlePotions = minProjectedBattlePotions;
        MinCombatEndedTurn = minCombatEndedTurn;
        MinEnemyHp = minEnemyHp;
        MaxVictoryScore = maxVictoryScore;
    }

    /// <summary>
    /// Compares two upper bounds in the exact lexicographic quality order: returns positive if
    /// <paramref name="a"/> is looser (higher possible route quality) than <paramref name="b"/>,
    /// negative if <paramref name="a"/> is tighter than <paramref name="b"/>, and <c>0</c> if equal.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareLex(in HotTrackUpperBound a, in HotTrackUpperBound b)
    {
        if (!a.IsBounded)
            return b.IsBounded ? 1 : 0;
        if (!b.IsBounded)
            return -1;
        if (a.IsDead)
            return b.IsDead ? 0 : -1;
        if (b.IsDead)
            return 1;

        int cmp = a.MaxValueCenti.CompareTo(b.MaxValueCenti);
        if (cmp != 0)
            return cmp;
        cmp = a.MaxNetHpDeltaCenti.CompareTo(b.MaxNetHpDeltaCenti);
        if (cmp != 0)
            return cmp;
        cmp = a.HasUnboundedGrowthUpside.CompareTo(b.HasUnboundedGrowthUpside);
        if (cmp != 0)
            return cmp;
        cmp = b.MinProjectedBattleHpLost.CompareTo(a.MinProjectedBattleHpLost);
        if (cmp != 0)
            return cmp;
        cmp = b.MinProjectedBattlePotions.CompareTo(a.MinProjectedBattlePotions);
        if (cmp != 0)
            return cmp;
        cmp = b.MinCombatEndedTurn.CompareTo(a.MinCombatEndedTurn);
        if (cmp != 0)
            return cmp;
        cmp = b.MinEnemyHp.CompareTo(a.MinEnemyHp);
        if (cmp != 0)
            return cmp;
        return a.MaxVictoryScore.CompareTo(b.MaxVictoryScore);
    }

    /// <summary>
    /// Intersection of two valid upper bounds on the same route set: returns <c>min_lex(this, other)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HotTrackUpperBound TighterOf(in HotTrackUpperBound other)
    {
        int cmp = CompareLex(in this, in other);
        if (cmp < 0)
            return this;
        if (cmp > 0)
            return other;
        if (!IsBounded || IsDead)
            return this;
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: MaxValueCenti,
            maxNetHpDeltaCenti: MaxNetHpDeltaCenti,
            requiresAllTargets: RequiresAllTargets || other.RequiresAllTargets,
            hasUnboundedGrowthUpside: HasUnboundedGrowthUpside && other.HasUnboundedGrowthUpside,
            minProjectedBattleHpLost: MinProjectedBattleHpLost,
            minProjectedBattlePotions: MinProjectedBattlePotions,
            minCombatEndedTurn: MinCombatEndedTurn,
            minEnemyHp: MinEnemyHp,
            maxVictoryScore: MaxVictoryScore);
    }

    /// <summary>
    /// Union of valid upper bounds over two disjoint subsets: returns <c>max_lex(a, b)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotTrackUpperBound UnionOf(in HotTrackUpperBound a, in HotTrackUpperBound b)
    {
        int cmp = CompareLex(in a, in b);
        if (cmp > 0)
            return a;
        if (cmp < 0)
            return b;
        if (!a.IsBounded || a.IsDead)
            return a;
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: a.MaxValueCenti,
            maxNetHpDeltaCenti: a.MaxNetHpDeltaCenti,
            requiresAllTargets: a.RequiresAllTargets || b.RequiresAllTargets,
            hasUnboundedGrowthUpside: a.HasUnboundedGrowthUpside || b.HasUnboundedGrowthUpside,
            minProjectedBattleHpLost: a.MinProjectedBattleHpLost,
            minProjectedBattlePotions: a.MinProjectedBattlePotions,
            minCombatEndedTurn: a.MinCombatEndedTurn,
            minEnemyHp: a.MinEnemyHp,
            maxVictoryScore: a.MaxVictoryScore);
    }
}

/// <summary>
/// Single authoritative zero-allocation upper-bound engine shared across L1 (static dual-track ceilings &amp;
/// paid-track retirement), L2 (lossless prefix frontier bound extraction), and L3 (in-tree incumbent pruning).
/// All intermediate arithmetic uses overflow-safe 64-bit integer math in exact centi-HP with zero wall-clock dependencies.
/// </summary>
internal static class HotEconomicUpperBounds
{
    internal const int ExactSubsetMaxPaidSlots = 6;
    internal const byte HealKindNone = 0;
    internal const byte HealKindBloodPotion = 1;
    internal const byte HealKindAmbergris = 2;
    internal const byte HealKindRegenPotion = 3;
    internal const byte HealKindFruitJuice = 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FitsIntCenti(long value)
        => value > int.MinValue && value <= int.MaxValue;

    /// <summary>
    /// Requires <paramref name="value"/> to stay at or above the saturated terminal floor
    /// (<c>int.MinValue + 1</c>) and strictly below <c>long.MaxValue</c>, preserving <c>B_V &gt;= V_term</c>
    /// even if a terminal victory saturates <see cref="HotRouteQuality.ComputeNetPersistentHpDeltaCenti"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FitsLongValue(long value)
        => value > int.MinValue && value < long.MaxValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long TriangularLong(long n)
        => n > 0L ? (n * (n + 1L)) / 2L : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CombineMaxLex(ref long bestV, ref int bestHp, long candV, int candHp)
    {
        if (candV > bestV)
        {
            bestV = candV;
            bestHp = candHp;
        }
        else if (candV == bestV && candHp > bestHp)
        {
            bestHp = candHp;
        }
    }

    /// <summary>
    /// Exact piecewise MaxHP contribution in centi-HP matching
    /// <see cref="HotRouteQuality.ComputeNetPersistentHpDeltaCenti"/> (with <c>feedMaxHpExcluded == 0</c>),
    /// capturing both above-initial MaxHP gain credit and below-initial MaxHP loss penalty removal.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ComputeMaxHpTermCenti(long clampedMaxHp, in HotSearchPolicy policy)
    {
        if (policy.StrategicBossHpRelief == BossHpRelief.RunEnding)
            return 0L;

        long initialMaxHp = policy.InitialPlayerMaxHp;
        long gain = Math.Max(0L, clampedMaxHp - initialMaxHp);
        long loss = Math.Max(0L, initialMaxHp - clampedMaxHp);
        long gainCenti = !policy.IgnoreLongTermRewards
            ? gain * HotSearchConstants.MaxHpGainWeightCenti
            : 0L;
        long lossCenti = loss * HotSearchConstants.MaxHpLossWeightCenti;
        return gainCenti - lossCenti;
    }

    /// <summary>
    /// Computes the exact monotone upper bound in 64-bit centi-HP on the HP + post-combat relic heal + MaxHP delta
    /// + MeatOnTheBone portion of <see cref="HotRouteQuality.ComputeNetPersistentHpDeltaCenti"/> for any clean
    /// (<c>DeathSaveUseCount == 0</c>) victory ending at <c>hp &lt;= maxReachableHp</c> and
    /// <c>maxHp &lt;= maxReachableMaxHp</c> (with <c>feedMaxHpExcluded == 0</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ComputeMaxHpAndPostHealCenti(
        long maxReachableHp,
        long maxReachableMaxHp,
        in HotSearchPolicy policy)
    {
        long clampedMaxHp = Math.Max(1L, maxReachableMaxHp);
        long clampedHp = Math.Clamp(maxReachableHp, 0L, clampedMaxHp);
        long hpScale = HotRouteQuality.PersistentHpScale(policy.StrategicBossHpRelief);
        long uncondHeal = Math.Max(0L, (long)policy.PostCombatRelicHeal.UnconditionalHeal);

        long mono1 = Math.Clamp(uncondHeal, 0L, Math.Max(0L, clampedMaxHp - clampedHp));
        long bestHpPart = (clampedHp + mono1 - (long)policy.InitialPlayerHp) * hpScale;

        if (policy.HasMeatOnTheBoneTarget
            && policy.PostCombatRelicHeal.WoundedHeal > 0
            && policy.PostCombatRelicHeal.WoundedHpPercent > 0)
        {
            long woundedCap = Math.Min(clampedHp, (clampedMaxHp * (long)policy.PostCombatRelicHeal.WoundedHpPercent) / 100L);
            if (woundedCap > 0L)
            {
                long mono2 = Math.Clamp(uncondHeal, 0L, Math.Max(0L, clampedMaxHp - woundedCap));
                long meatCreditCenti = (long)ActEndingBossPolicy.PersistentValueOfRecoveredHp(
                    policy.PostCombatRelicHeal.WoundedHeal,
                    policy.StrategicBossHpRelief) * HotSearchConstants.HpFixedScale;
                long hpPart2 = (woundedCap + mono2 - (long)policy.InitialPlayerHp) * hpScale + meatCreditCenti;
                if (hpPart2 > bestHpPart)
                    bestHpPart = hpPart2;
            }
        }

        return bestHpPart + ComputeMaxHpTermCenti(clampedMaxHp, in policy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ComputeReplacementCreditUpperCenti(
        byte emptyPotionSlots,
        ushort consumedPotionMask,
        bool allowPaidOptionalPotions,
        in HotSearchPolicy policy)
    {
        if (!policy.BeltFullAtRoot || policy.BaseReplacementCreditCenti <= 0)
            return 0L;

        if (emptyPotionSlots > 0
            || policy.ZeroCostOptionalPotionCount > 0
            || policy.ForcedDirectiveCount > 0)
        {
            return policy.BaseReplacementCreditCenti;
        }

        if (allowPaidOptionalPotions && (policy.PaidOptionalSlotMask & ~consumedPotionMask) != 0)
            return policy.BaseReplacementCreditCenti;

        return 0L;
    }

    /// <summary>
    /// L1 static theoretical upper bound for the <c>ZeroPaid</c> track (<c>OptionalPaidPotionCount == 0</c>).
    /// </summary>
    public static HotTrackUpperBound ComputeStaticZeroPaidCeiling(in HotSearchPolicy policy)
    {
        if (policy.InitialPlayerMaxHp <= 0)
            return HotTrackUpperBound.Unbounded;

        if (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
            && policy.ForcedDirectiveCount == 0
            && policy.ZeroCostOptionalPotionCount == 0
            && !policy.CanGenerateRockAtTurnSetup
            && !(policy.HasAlchemizeInDeck && !policy.HasSozu)
            && !policy.HasRootCombatGeneratedPotion)
        {
            return HotTrackUpperBound.Dead;
        }

        if (policy.HasNonPotionNonDeathSaveHealOrUnknown
            || policy.HasForcedOrZeroCostHealOrUnknownPotion
            || policy.HasRootCombatGeneratedPotion
            || ((policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu)
            || policy.HasPureGrowthTargets
            || policy.HasCardPlayTargets
            || policy.HasPotentialGrowthUpside)
        {
            return HotTrackUpperBound.Unbounded;
        }

        long hpAndMeatCenti = ComputeMaxHpAndPostHealCenti(policy.InitialPlayerHp, policy.InitialPlayerMaxHp, in policy);
        long replacementCenti = ComputeReplacementCreditUpperCenti(
            emptyPotionSlots: policy.EmptyRootPotionSlots,
            consumedPotionMask: 0,
            allowPaidOptionalPotions: false,
            in policy);
        long maxNetHpDeltaLong = hpAndMeatCenti
            + policy.MaxNonMeatRelicCreditCenti
            + replacementCenti;

        if (!FitsIntCenti(maxNetHpDeltaLong) || !FitsLongValue(maxNetHpDeltaLong))
            return HotTrackUpperBound.Unbounded;

        int maxNetHpDeltaCenti = (int)maxNetHpDeltaLong;
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: maxNetHpDeltaLong,
            maxNetHpDeltaCenti: maxNetHpDeltaCenti,
            requiresAllTargets: policy.HasAnyStrategyTargets,
            hasUnboundedGrowthUpside: false,
            minProjectedBattleHpLost: policy.BattleHpLostSoFar,
            minProjectedBattlePotions: policy.BattlePotionsUsedSoFar + policy.MinimumRequiredPotionUses,
            minCombatEndedTurn: policy.StartTurnNumber,
            minEnemyHp: 0,
            maxVictoryScore: long.MaxValue);
    }

    /// <summary>
    /// L1 static theoretical upper bound for the <c>Paid</c> track (<c>OptionalPaidPotionCount &gt;= 1</c>).
    /// </summary>
    public static HotTrackUpperBound ComputeStaticPaidCeiling(in HotSearchPolicy policy)
    {
        if (policy.EffectivePotionPolicy == SolverPotionPolicy.Disabled)
            return HotTrackUpperBound.Dead;

        bool hasAlchemizeOrForcedEntropic = (policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu;
        // L0 consistency guard: never classify Paid track as Dead while any non-Sozu potion/unknown source
        // (including DetachedCards / HistoryCourseCard Alchemize or unknown generation) could create a potion.
        bool canObtainNewPotion = !policy.HasSozu
            && (policy.HasAlchemizeInDeck
                || policy.HasForcedEntropicBrew
                || policy.HasForcedOrZeroCostHealOrUnknownPotion
                || policy.HasNonPotionNonDeathSaveHealOrUnknown);
        if (policy.PaidOptionalPotionCount == 0 && !policy.HasRootCombatGeneratedPotion && !canObtainNewPotion)
            return HotTrackUpperBound.Dead;

        if (policy.InitialPlayerMaxHp <= 0
            || policy.HasNonPotionNonDeathSaveHealOrUnknown
            || policy.HasForcedOrZeroCostHealOrUnknownPotion
            || policy.HasRootCombatGeneratedPotion
            || hasAlchemizeOrForcedEntropic
            || policy.PaidUnknownGenSlotMask != 0
            || policy.PaidEntropicBrewSlotMask != 0
            || policy.PaidUnboundedHealSlotMask != 0
            || (policy.HasPaidHealPotion && policy.HasModifyHealAmountHook)
            || policy.HasPureGrowthTargets
            || policy.HasCardPlayTargets
            || policy.HasPotentialGrowthUpside)
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (!TryEvaluatePaidSubsetBoundCore(
                playerHp: policy.InitialPlayerHp,
                playerMaxHp: policy.InitialPlayerMaxHp,
                deathSaveUseCount: 0,
                potionInventoryCreditHp: 0,
                emptyPotionSlots: policy.EmptyRootPotionSlots,
                potionMask: 0,
                currentNetPotionCostCenti: 0,
                allowPaidOptionalPotions: true,
                requireNonEmptyPaid: true,
                in policy,
                out long maxV,
                out int maxNetHpDelta,
                out byte minAddedPaidPotions,
                activeRegenStacks: 0,
                combatGeneratedPotionMask: 0,
                isVictory: false,
                currentExplicitPotionCount: 0,
                currentOptionalPaidPotionCount: 0,
                maxPotionUses: -1,
                maxOptionalPaidPotions: -1))
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (maxV == long.MinValue)
            return HotTrackUpperBound.Dead;

        int minPaidPotions = policy.BattlePotionsUsedSoFar
            + Math.Max(policy.MinimumRequiredPotionUses, policy.ForcedDirectiveCount + Math.Max(1, (int)minAddedPaidPotions));
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: maxV,
            maxNetHpDeltaCenti: maxNetHpDelta,
            requiresAllTargets: policy.HasAnyStrategyTargets,
            hasUnboundedGrowthUpside: false,
            minProjectedBattleHpLost: policy.BattleHpLostSoFar,
            minProjectedBattlePotions: minPaidPotions,
            minCombatEndedTurn: policy.StartTurnNumber,
            minEnemyHp: 0,
            maxVictoryScore: long.MaxValue);
    }

    /// <summary>
    /// Fast root-level eligibility gate for L2/L3 per-node finite upper bounds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanComputeNodeUpperBound(in HotSearchPolicy policy, bool allowPaidOptionalPotions)
    {
        if (policy.InitialPlayerMaxHp <= 0
            || policy.HasNonPotionNonDeathSaveHealOrUnknown
            || policy.HasForcedOrZeroCostHealOrUnknownPotion
            || policy.HasPureGrowthTargets
            || policy.HasCardPlayTargets
            || policy.HasPotentialGrowthUpside
            || policy.HasRootCombatGeneratedPotion
            || ((policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu))
        {
            return false;
        }

        if (allowPaidOptionalPotions && policy.HasPaidHealPotion && policy.HasModifyHealAmountHook)
            return false;

        return true;
    }

    /// <summary>
    /// Shared per-node eligibility check supporting both root-static clean gates and per-subtree
    /// dynamically scanned <see cref="HotSubtreeHazardFlags"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanComputeNodeUpperBoundForSubtree(
        in HotSearchPolicy policy,
        bool allowPaidOptionalPotions,
        HotSubtreeHazardFlags subtreeHazards)
    {
        if ((subtreeHazards & HotSubtreeHazardFlags.Scanned) == 0)
            return CanComputeNodeUpperBound(in policy, allowPaidOptionalPotions);

        if (policy.InitialPlayerMaxHp <= 0
            || policy.HasForcedOrZeroCostHealOrUnknownPotion
            || policy.HasPureGrowthTargets
            || policy.HasCardPlayTargets
            || (policy.HasForcedEntropicBrew && !policy.HasSozu))
        {
            return false;
        }

        if ((subtreeHazards & HotSubtreeHazardFlags.BlocksZeroPaidBound) != 0)
            return false;

        if (allowPaidOptionalPotions
            && policy.HasPaidHealPotion
            && (policy.HasModifyHealAmountHook || (subtreeHazards & HotSubtreeHazardFlags.ModifyHealHook) != 0))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Sound O(1) terminal upper bound for any clean (<c>DeathSaveUseCount == 0</c>) victory reachable from
    /// a node on either <c>ZeroPaid</c> (<paramref name="allowPaidOptionalPotions"/> == <c>false</c>) or
    /// <c>AnyPotion</c> (<paramref name="allowPaidOptionalPotions"/> == <c>true</c>) track.
    /// Uses exact joint subset enumeration cached by mask when remaining paid optional slots &lt;= 6,
    /// falling back smoothly to O(k) per-slot relaxation for larger modded belts.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryComputeNodeTerminalUpperBound(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        int currentNetPotionCostCenti,
        bool allowPaidOptionalPotions,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool isVictory = false,
        int currentExplicitPotionCount = -1,
        int currentOptionalPaidPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0)
        => TryEvaluatePaidSubsetBoundCore(
            playerHp,
            playerMaxHp,
            deathSaveUseCount,
            potionInventoryCreditHp,
            emptyPotionSlots,
            potionMask,
            currentNetPotionCostCenti,
            allowPaidOptionalPotions,
            requireNonEmptyPaid: false,
            in policy,
            out upperBoundValueCenti,
            out upperBoundHpDeltaCenti,
            out _,
            activeRegenStacks,
            combatGeneratedPotionMask,
            isVictory,
            currentExplicitPotionCount,
            currentOptionalPaidPotionCount,
            maxPotionUses,
            maxOptionalPaidPotions,
            subtreeHazards,
            nodeGrowthHpCredit,
            nodeAlchemizeCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryComputeNodeTerminalUpperBoundWithMinPotions(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        int currentNetPotionCostCenti,
        bool allowPaidOptionalPotions,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool isVictory = false,
        int currentExplicitPotionCount = -1,
        int currentOptionalPaidPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0)
        => TryEvaluatePaidSubsetBoundCore(
            playerHp,
            playerMaxHp,
            deathSaveUseCount,
            potionInventoryCreditHp,
            emptyPotionSlots,
            potionMask,
            currentNetPotionCostCenti,
            allowPaidOptionalPotions,
            requireNonEmptyPaid: false,
            in policy,
            out upperBoundValueCenti,
            out upperBoundHpDeltaCenti,
            out minAddedPaidPotions,
            activeRegenStacks,
            combatGeneratedPotionMask,
            isVictory,
            currentExplicitPotionCount,
            currentOptionalPaidPotionCount,
            maxPotionUses,
            maxOptionalPaidPotions,
            subtreeHazards,
            nodeGrowthHpCredit,
            nodeAlchemizeCount);

    /// <summary>
    /// Sound O(1) upper bound specifically for clean <c>Paid</c>-track victories (<c>OptionalPaidPotionCount &gt;= 1</c>)
    /// extending a node in a full-policy pass. When <paramref name="optionalPaidPotionCount"/> == 0, enforces that
    /// at least one remaining paid potion slot must be spent.
    /// </summary>
    public static bool TryComputeNodePaidTrackUpperBound(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        byte optionalPaidPotionCount,
        int currentNetPotionCostCenti,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool isVictory = false,
        int currentExplicitPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0)
        => TryEvaluatePaidSubsetBoundCore(
            playerHp,
            playerMaxHp,
            deathSaveUseCount,
            potionInventoryCreditHp,
            emptyPotionSlots,
            potionMask,
            currentNetPotionCostCenti,
            allowPaidOptionalPotions: true,
            requireNonEmptyPaid: optionalPaidPotionCount == 0,
            in policy,
            out upperBoundValueCenti,
            out upperBoundHpDeltaCenti,
            out _,
            activeRegenStacks,
            combatGeneratedPotionMask,
            isVictory,
            currentExplicitPotionCount,
            currentOptionalPaidPotionCount: optionalPaidPotionCount,
            maxPotionUses,
            maxOptionalPaidPotions,
            subtreeHazards,
            nodeGrowthHpCredit,
            nodeAlchemizeCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryComputeNodePaidTrackUpperBoundWithMinPotions(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        byte optionalPaidPotionCount,
        int currentNetPotionCostCenti,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool isVictory = false,
        int currentExplicitPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0)
        => TryEvaluatePaidSubsetBoundCore(
            playerHp,
            playerMaxHp,
            deathSaveUseCount,
            potionInventoryCreditHp,
            emptyPotionSlots,
            potionMask,
            currentNetPotionCostCenti,
            allowPaidOptionalPotions: true,
            requireNonEmptyPaid: optionalPaidPotionCount == 0,
            in policy,
            out upperBoundValueCenti,
            out upperBoundHpDeltaCenti,
            out minAddedPaidPotions,
            activeRegenStacks,
            combatGeneratedPotionMask,
            isVictory,
            currentExplicitPotionCount,
            currentOptionalPaidPotionCount: optionalPaidPotionCount,
            maxPotionUses,
            maxOptionalPaidPotions,
            subtreeHazards,
            nodeGrowthHpCredit,
            nodeAlchemizeCount);

    private static bool TryEvaluatePaidSubsetBoundCore(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        int currentNetPotionCostCenti,
        bool allowPaidOptionalPotions,
        bool requireNonEmptyPaid,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions,
        int activeRegenStacks,
        ushort combatGeneratedPotionMask,
        bool isVictory,
        int currentExplicitPotionCount,
        int currentOptionalPaidPotionCount,
        int maxPotionUses,
        int maxOptionalPaidPotions,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0)
    {
        upperBoundValueCenti = long.MaxValue;
        upperBoundHpDeltaCenti = int.MaxValue;
        minAddedPaidPotions = 0;

        if (!CanComputeNodeUpperBoundForSubtree(in policy, allowPaidOptionalPotions, subtreeHazards))
            return false;
        if (currentNetPotionCostCenti < 0 || currentNetPotionCostCenti >= int.MaxValue)
            return false;

        // P0-2 soundness guard: when a root RegenPotion was consumed and live stacks were NOT inspected
        // (activeRegenStacks < 0 or RegenPowerDefId == 0), remain Unbounded. When live stacks ARE inspected
        // (activeRegenStacks > 0), also require !HasModifyHealAmountHook before bounding via exact T(live + added).
        if ((activeRegenStacks < 0 || policy.RegenPowerDefId == 0)
            && (potionMask & policy.RootRegenPotionSlotMask) != 0)
        {
            return false;
        }
        bool hasModifyHeal = policy.HasModifyHealAmountHook
            || (subtreeHazards & HotSubtreeHazardFlags.ModifyHealHook) != 0;
        if (activeRegenStacks > 0 && hasModifyHeal)
            return false;

        // P0-3: Descendants of any consumed generator / unknown-gen / unbounded-heal potion, or any node
        // currently carrying a combat-generated potion in the belt, remain unbounded until resolved.
        if ((potionMask & (policy.PaidUnknownGenSlotMask | policy.EntropicBrewSlotMask | policy.PaidUnboundedHealSlotMask)) != 0
            || combatGeneratedPotionMask != 0)
        {
            return false;
        }

        // Ongoing nodes only have positive PotionInventoryCreditHp when live combat-generated potions exist.
        if (!isVictory && potionInventoryCreditHp > 0)
            return false;
        if (isVictory)
        {
            if (!policy.BeltFullAtRoot && potionInventoryCreditHp > 0)
                return false;
            if (policy.BeltFullAtRoot && potionInventoryCreditHp > policy.ReplacementHpCredit)
                return false;
        }

        if (deathSaveUseCount > 0)
        {
            upperBoundValueCenti = long.MinValue;
            upperBoundHpDeltaCenti = int.MinValue;
            minAddedPaidPotions = byte.MaxValue;
            return true;
        }

        ushort remainingPaidMask = (!isVictory && allowPaidOptionalPotions)
            ? (ushort)(policy.PaidOptionalSlotMask & ~potionMask)
            : (ushort)0;
        int remainingCount = System.Numerics.BitOperations.PopCount(remainingPaidMask);

        bool hasUnconsumedForcedOrFree = !isVictory
            && ((policy.ForcedPotionSlotMask & ~potionMask) != 0
                || (policy.ZeroCostOptionalSlotMask != 0
                    ? (policy.ZeroCostOptionalSlotMask & ~potionMask) != 0
                    : policy.ZeroCostOptionalPotionCount > 0));

        int minSubsetSize = requireNonEmptyPaid ? 1 : 0;
        if (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
            && currentExplicitPotionCount >= 0
            && currentExplicitPotionCount < policy.MinimumRequiredPotionUses
            && !hasUnconsumedForcedOrFree
            && (isVictory || !policy.CanGenerateRockAtTurnSetup))
        {
            int neededPaid = policy.MinimumRequiredPotionUses - currentExplicitPotionCount;
            if (neededPaid > minSubsetSize)
                minSubsetSize = neededPaid;
        }

        int maxSubsetSize = isVictory ? 0 : remainingCount;
        if (maxPotionUses >= 0 && currentExplicitPotionCount >= 0)
            maxSubsetSize = Math.Min(maxSubsetSize, Math.Max(0, maxPotionUses - currentExplicitPotionCount));
        if (maxOptionalPaidPotions >= 0 && currentOptionalPaidPotionCount >= 0)
            maxSubsetSize = Math.Min(maxSubsetSize, Math.Max(0, maxOptionalPaidPotions - currentOptionalPaidPotionCount));

        if (maxSubsetSize < minSubsetSize || remainingCount < minSubsetSize)
        {
            upperBoundValueCenti = long.MinValue;
            upperBoundHpDeltaCenti = int.MinValue;
            minAddedPaidPotions = byte.MaxValue;
            return true;
        }

        long liveRegenStacks = isVictory ? 0L : Math.Max(0L, (long)activeRegenStacks);
        if (liveRegenStacks > 100_000_000L)
            return false;

        long clampedPlayerMaxHp = Math.Max(1L, (long)playerMaxHp);
        bool beltDropActive = policy.BeltFullAtRoot && policy.BaseReplacementCreditCenti > 0;
        bool canFreeSlotWithoutPaid = emptyPotionSlots > 0 || hasUnconsumedForcedOrFree;
        long baseReplacementCenti = policy.BaseReplacementCreditCenti;
        long earnedGrowthCenti = nodeGrowthHpCredit != 0
            ? (long)policy.EconomicGrowthHp(nodeGrowthHpCredit, nodeAlchemizeCount) * HotSearchConstants.HpFixedScale
            : 0L;
        long maxNonMeatRelicCenti = policy.MaxNonMeatRelicCreditCenti + earnedGrowthCenti;

        // Fast exact O(1) evaluation when only the empty subset S = {} is legal (ZeroPaid or cap reached).
        if (maxSubsetSize == 0)
        {
            long regenHeal0 = TriangularLong(liveRegenStacks);
            long maxReachableHp0 = Math.Min(clampedPlayerMaxHp, (long)playerHp + regenHeal0);
            long hpAndMeat0 = ComputeMaxHpAndPostHealCenti(maxReachableHp0, clampedPlayerMaxHp, in policy);
            long repl0 = (beltDropActive && canFreeSlotWithoutPaid) ? baseReplacementCenti : 0L;
            long h0 = hpAndMeat0 + maxNonMeatRelicCenti + repl0;
            long v0 = h0 - currentNetPotionCostCenti;
            if (!FitsIntCenti(h0) || !FitsLongValue(v0))
                return false;
            upperBoundHpDeltaCenti = (int)h0;
            upperBoundValueCenti = v0;
            minAddedPaidPotions = 0;
            return true;
        }

        // At least one non-empty paid subset is legal; any unknown-gen / EntropicBrew / unbounded-heal
        // slot in remainingPaidMask can belong to a legal subset and must return Unbounded until resolved.
        if ((remainingPaidMask & (policy.PaidUnknownGenSlotMask | policy.EntropicBrewSlotMask | policy.PaidUnboundedHealSlotMask)) != 0)
            return false;
        if ((remainingPaidMask & policy.PaidHealPotionSlotMask) != 0 && hasModifyHeal)
            return false;

        if (remainingCount <= ExactSubsetMaxPaidSlots)
        {
            if (policy.PaidOptionalCompactCount > 0 && policy.PaidSubsetTable.Length > 0)
            {
                return TryEvaluateCachedSmallBeltSubsets(
                    playerHp,
                    clampedPlayerMaxHp,
                    liveRegenStacks,
                    remainingPaidMask,
                    currentNetPotionCostCenti,
                    minSubsetSize,
                    maxSubsetSize,
                    beltDropActive,
                    canFreeSlotWithoutPaid,
                    baseReplacementCenti,
                    maxNonMeatRelicCenti,
                    in policy,
                    out upperBoundValueCenti,
                    out upperBoundHpDeltaCenti,
                    out minAddedPaidPotions);
            }

            return TryEvaluateUncachedSmallBeltSubsets(
                playerHp,
                clampedPlayerMaxHp,
                liveRegenStacks,
                remainingPaidMask,
                currentNetPotionCostCenti,
                minSubsetSize,
                maxSubsetSize,
                beltDropActive,
                canFreeSlotWithoutPaid,
                baseReplacementCenti,
                maxNonMeatRelicCenti,
                in policy,
                out upperBoundValueCenti,
                out upperBoundHpDeltaCenti,
                out minAddedPaidPotions);
        }

        return TryEvaluateOverCapPaidRelaxation(
            playerHp,
            clampedPlayerMaxHp,
            liveRegenStacks,
            remainingPaidMask,
            currentNetPotionCostCenti,
            minSubsetSize,
            beltDropActive,
            canFreeSlotWithoutPaid,
            baseReplacementCenti,
            maxNonMeatRelicCenti,
            in policy,
            out upperBoundValueCenti,
            out upperBoundHpDeltaCenti,
            out minAddedPaidPotions);
    }

    private static bool TryEvaluateCachedSmallBeltSubsets(
        int playerHp,
        long clampedPlayerMaxHp,
        long liveRegenStacks,
        ushort remainingPaidMask,
        int currentNetPotionCostCenti,
        int minSubsetSize,
        int maxSubsetSize,
        bool beltDropActive,
        bool canFreeSlotWithoutPaid,
        long baseReplacementCenti,
        long maxNonMeatRelicCenti,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions)
    {
        upperBoundValueCenti = long.MaxValue;
        upperBoundHpDeltaCenti = int.MaxValue;
        minAddedPaidPotions = 0;

        int k = policy.PaidOptionalCompactCount;
        uint slotMap = policy.PaidCompactSlotMap;
        int remCompact = 0;
        for (int i = 0; i < k; i++)
        {
            int slot = (int)((slotMap >> (i * 4)) & 0xFU);
            if ((remainingPaidMask & (1 << slot)) != 0)
                remCompact |= 1 << i;
        }

        // Pure non-heal valid slots are ordered by ascending minSpend at the LSBs of PaidCompactSlotMap.
        // When minSubsetSize <= 1, drinking >=2 pure non-heal potions is strictly dominated by drinking only
        // the single cheapest remaining pure non-heal slot (lowest set bit), giving 100% identical bounds faster.
        int remNonHeal = remCompact & policy.PaidPureNonHealCompactMask;
        int effectiveCompact = (minSubsetSize <= 1 && remNonHeal != 0)
            ? (remCompact & ~remNonHeal) | (remNonHeal & -remNonHeal)
            : remCompact;

        HotPaidSubsetEntry[] table = policy.PaidSubsetTable;
        short[] healParams = policy.PaidSlotHealParam;
        bool atRootMaxHp = clampedPlayerMaxHp == policy.InitialPlayerMaxHp;

        bool foundAny = false;
        long bestV = long.MinValue;
        int bestH = int.MinValue;
        byte bestPotions = byte.MaxValue;

        for (int sub = effectiveCompact; ; sub = (sub - 1) & effectiveCompact)
        {
            ref readonly HotPaidSubsetEntry e = ref table[sub];
            if (e.PotionCount >= minSubsetSize && e.PotionCount <= maxSubsetSize)
            {
                if (e.HasUnboundedOrUnknown)
                    return false;

                long totalSpend = (long)currentNetPotionCostCenti + e.MinSpendCenti;
                if (totalSpend > int.MaxValue)
                    return false;

                long fjGain = e.FruitJuiceMaxHpGain;
                long maxHpS = clampedPlayerMaxHp + fjGain;
                if (maxHpS > int.MaxValue)
                    return false;

                long percentHealHp = 0L;
                if (e.PercentHealLocalMask != 0)
                {
                    if (atRootMaxHp)
                    {
                        percentHealHp = e.RootPercentHealHp;
                    }
                    else
                    {
                        uint pm = e.PercentHealLocalMask;
                        while (pm != 0)
                        {
                            int ci = System.Numerics.BitOperations.TrailingZeroCount(pm);
                            pm &= pm - 1;
                            int slot = (int)((slotMap >> (ci * 4)) & 0xFU);
                            long param = Math.Max(0, (int)healParams[slot]);
                            percentHealHp += (maxHpS * param) / 100L;
                        }
                    }
                }

                long totalRegen = liveRegenStacks + e.AddedRegenStacks;
                if (totalRegen > 100_000_000L)
                    return false;

                long regenHealHp = TriangularLong(totalRegen);
                long maxReachableHpS = (long)playerHp + fjGain + percentHealHp + regenHealHp;
                if (maxReachableHpS > maxHpS)
                    maxReachableHpS = maxHpS;

                long hpAndMeat = ComputeMaxHpAndPostHealCenti(maxReachableHpS, maxHpS, in policy);
                long repl = (beltDropActive && (canFreeSlotWithoutPaid || e.PotionCount > 0))
                    ? baseReplacementCenti
                    : 0L;
                long hLong = hpAndMeat + maxNonMeatRelicCenti + repl;
                long vLong = hLong - totalSpend;
                if (!FitsIntCenti(hLong) || !FitsLongValue(vLong))
                    return false;

                int hInt = (int)hLong;
                if (!foundAny
                    || vLong > bestV
                    || (vLong == bestV && (hInt > bestH || (hInt == bestH && e.PotionCount < bestPotions))))
                {
                    foundAny = true;
                    bestV = vLong;
                    bestH = hInt;
                    bestPotions = e.PotionCount;
                }
            }

            if (sub == 0)
                break;
        }

        if (!foundAny)
        {
            upperBoundValueCenti = long.MinValue;
            upperBoundHpDeltaCenti = int.MinValue;
            minAddedPaidPotions = byte.MaxValue;
            return true;
        }

        upperBoundValueCenti = bestV;
        upperBoundHpDeltaCenti = bestH;
        minAddedPaidPotions = bestPotions;
        return true;
    }

    /// <summary>
    /// Zero-allocation exact subset enumeration for nodes with &lt;= 6 remaining paid slots whose root belt had &gt; 6 slots
    /// (so no root subset table was precomputed).
    /// </summary>
    private static bool TryEvaluateUncachedSmallBeltSubsets(
        int playerHp,
        long clampedPlayerMaxHp,
        long liveRegenStacks,
        ushort remainingPaidMask,
        int currentNetPotionCostCenti,
        int minSubsetSize,
        int maxSubsetSize,
        bool beltDropActive,
        bool canFreeSlotWithoutPaid,
        long baseReplacementCenti,
        long maxNonMeatRelicCenti,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions)
    {
        upperBoundValueCenti = long.MaxValue;
        upperBoundHpDeltaCenti = int.MaxValue;
        minAddedPaidPotions = 0;

        int[] minSpend = policy.PaidSlotMinSpendCenti;
        byte[] healKinds = policy.PaidSlotHealKind;
        short[] healParams = policy.PaidSlotHealParam;
        if (minSpend == null || minSpend.Length == 0)
            return false;

        Span<long> slotSpend = stackalloc long[ExactSubsetMaxPaidSlots];
        Span<byte> slotKind = stackalloc byte[ExactSubsetMaxPaidSlots];
        Span<long> slotParam = stackalloc long[ExactSubsetMaxPaidSlots];
        int k = 0;
        int cheapestNonHealIdx = -1;
        long cheapestNonHealSpend = long.MaxValue;

        uint scan = remainingPaidMask;
        while (scan != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(scan);
            scan &= scan - 1;
            if ((uint)slot >= (uint)minSpend.Length || minSpend[slot] < 0)
                return false;

            ushort bit = (ushort)(1 << slot);
            byte kind = healKinds != null && (uint)slot < (uint)healKinds.Length ? healKinds[slot] : HealKindNone;
            if ((policy.PaidHealPotionSlotMask & bit) != 0 && kind == HealKindNone)
                return false;

            long param = 0L;
            if (kind != HealKindNone)
            {
                if (policy.HasModifyHealAmountHook
                    || healParams == null
                    || (uint)slot >= (uint)healParams.Length
                    || kind is not (HealKindBloodPotion or HealKindAmbergris or HealKindRegenPotion or HealKindFruitJuice))
                {
                    return false;
                }
                param = Math.Max(0, (int)healParams[slot]);
            }
            else if (minSubsetSize <= 1)
            {
                if (minSpend[slot] < cheapestNonHealSpend)
                {
                    cheapestNonHealSpend = minSpend[slot];
                    if (cheapestNonHealIdx < 0)
                    {
                        cheapestNonHealIdx = k;
                        slotSpend[k] = minSpend[slot];
                        slotKind[k] = HealKindNone;
                        slotParam[k] = 0L;
                        k++;
                    }
                    else
                    {
                        slotSpend[cheapestNonHealIdx] = minSpend[slot];
                    }
                }
                continue;
            }

            slotSpend[k] = minSpend[slot];
            slotKind[k] = kind;
            slotParam[k] = param;
            k++;
        }

        bool foundAny = false;
        long bestV = long.MinValue;
        int bestH = int.MinValue;
        byte bestPotions = byte.MaxValue;

        int limit = 1 << k;
        for (int sub = 0; sub < limit; sub++)
        {
            int count = System.Numerics.BitOperations.PopCount((uint)sub);
            if (count < minSubsetSize || count > maxSubsetSize)
                continue;

            long totalSpend = currentNetPotionCostCenti;
            long fjGain = 0L;
            long addedRegen = 0L;
            uint percentMask = 0U;

            uint m = (uint)sub;
            while (m != 0)
            {
                int i = System.Numerics.BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                totalSpend += slotSpend[i];
                if (totalSpend > int.MaxValue)
                    return false;
                switch (slotKind[i])
                {
                    case HealKindBloodPotion:
                    case HealKindAmbergris:
                        percentMask |= 1U << i;
                        break;
                    case HealKindRegenPotion:
                        addedRegen += slotParam[i];
                        break;
                    case HealKindFruitJuice:
                        fjGain += slotParam[i];
                        break;
                }
            }

            long maxHpS = clampedPlayerMaxHp + fjGain;
            if (maxHpS > int.MaxValue)
                return false;

            long percentHealHp = 0L;
            while (percentMask != 0)
            {
                int i = System.Numerics.BitOperations.TrailingZeroCount(percentMask);
                percentMask &= percentMask - 1;
                percentHealHp += (maxHpS * slotParam[i]) / 100L;
            }

            long totalRegen = liveRegenStacks + addedRegen;
            if (totalRegen > 100_000_000L)
                return false;

            long maxReachableHpS = (long)playerHp + fjGain + percentHealHp + TriangularLong(totalRegen);
            if (maxReachableHpS > maxHpS)
                maxReachableHpS = maxHpS;

            long hpAndMeat = ComputeMaxHpAndPostHealCenti(maxReachableHpS, maxHpS, in policy);
            long repl = (beltDropActive && (canFreeSlotWithoutPaid || count > 0))
                ? baseReplacementCenti
                : 0L;
            long hLong = hpAndMeat + maxNonMeatRelicCenti + repl;
            long vLong = hLong - totalSpend;
            if (!FitsIntCenti(hLong) || !FitsLongValue(vLong))
                return false;

            int hInt = (int)hLong;
            byte pCount = (byte)count;
            if (!foundAny
                || vLong > bestV
                || (vLong == bestV && (hInt > bestH || (hInt == bestH && pCount < bestPotions))))
            {
                foundAny = true;
                bestV = vLong;
                bestH = hInt;
                bestPotions = pCount;
            }
        }

        if (!foundAny)
        {
            upperBoundValueCenti = long.MinValue;
            upperBoundHpDeltaCenti = int.MinValue;
            minAddedPaidPotions = byte.MaxValue;
            return true;
        }

        upperBoundValueCenti = bestV;
        upperBoundHpDeltaCenti = bestH;
        minAddedPaidPotions = bestPotions;
        return true;
    }

    /// <summary>
    /// Smooth O(k) per-slot additive relaxation fallback when more than <see cref="ExactSubsetMaxPaidSlots"/> (6)
    /// optional paid potion slots remain unconsumed (e.g. modded &gt;6-slot belts), preserving bounded O(1) latency
    /// and full 64-bit soundness.
    /// </summary>
    private static bool TryEvaluateOverCapPaidRelaxation(
        int playerHp,
        long clampedPlayerMaxHp,
        long liveRegenStacks,
        ushort remainingPaidMask,
        int currentNetPotionCostCenti,
        int minSubsetSize,
        bool beltDropActive,
        bool canFreeSlotWithoutPaid,
        long baseReplacementCenti,
        long maxNonMeatRelicCenti,
        in HotSearchPolicy policy,
        out long upperBoundValueCenti,
        out int upperBoundHpDeltaCenti,
        out byte minAddedPaidPotions)
    {
        upperBoundValueCenti = long.MaxValue;
        upperBoundHpDeltaCenti = int.MaxValue;
        minAddedPaidPotions = 0;

        if (minSubsetSize > 1)
            return false;

        int[] minSpend = policy.PaidSlotMinSpendCenti;
        byte[] healKinds = policy.PaidSlotHealKind;
        short[] healParams = policy.PaidSlotHealParam;
        if (minSpend == null || minSpend.Length == 0)
            return false;

        ushort remainingHealMask = (ushort)(remainingPaidMask & policy.PaidHealPotionSlotMask);
        long remFjGain = 0L;
        long remRegenStacks = 0L;
        uint scan = remainingHealMask;
        while (scan != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(scan);
            scan &= scan - 1;
            if (healKinds == null || healParams == null || (uint)slot >= (uint)healKinds.Length || (uint)slot >= (uint)healParams.Length)
                return false;
            byte kind = healKinds[slot];
            if (kind == HealKindFruitJuice)
                remFjGain += Math.Max(0, (int)healParams[slot]);
            else if (kind == HealKindRegenPotion)
                remRegenStacks += Math.Max(0, (int)healParams[slot]);
        }

        long maxReachableMaxHp = clampedPlayerMaxHp + remFjGain;
        if (maxReachableMaxHp > int.MaxValue)
            return false;
        long totalRegenAll = liveRegenStacks + remRegenStacks;
        if (totalRegenAll > 100_000_000L)
            return false;

        long baseReachableHp = Math.Min(clampedPlayerMaxHp, (long)playerHp + TriangularLong(liveRegenStacks));
        long baseHpAndMeatCenti = ComputeMaxHpAndPostHealCenti(baseReachableHp, clampedPlayerMaxHp, in policy);
        long replacementUpperCenti = (beltDropActive && (canFreeSlotWithoutPaid || remainingPaidMask != 0))
            ? baseReplacementCenti
            : 0L;
        long baseNetHpDeltaCenti = baseHpAndMeatCenti + maxNonMeatRelicCenti + replacementUpperCenti;

        long hpScale = HotRouteQuality.PersistentHpScale(policy.StrategicBossHpRelief);
        long hpAtFull = ComputeMaxHpAndPostHealCenti(clampedPlayerMaxHp, clampedPlayerMaxHp, in policy);
        long nonFjHeadroomCenti = Math.Max(0L, hpAtFull - baseHpAndMeatCenti);

        long totalNonFjHealHp = TriangularLong(totalRegenAll);
        bool hasAnyPositiveNet = false;
        long sumPositiveNet = 0L;
        long maxSingleSlotNet = long.MinValue;
        long totalMinSpend = currentNetPotionCostCenti;

        uint paidScan = remainingPaidMask;
        while (paidScan != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(paidScan);
            paidScan &= paidScan - 1;
            if ((uint)slot >= (uint)minSpend.Length || minSpend[slot] < 0)
                return false;
            totalMinSpend += minSpend[slot];
            if (totalMinSpend > int.MaxValue)
                return false;

            long slotCapGrossCenti = 0L;
            byte kind = healKinds != null && (uint)slot < (uint)healKinds.Length ? healKinds[slot] : HealKindNone;
            if ((remainingHealMask & (1 << slot)) != 0 && kind == HealKindNone)
                return false;

            if (kind != HealKindNone)
            {
                if (healParams == null || (uint)slot >= (uint)healParams.Length)
                    return false;
                long param = Math.Max(0, (int)healParams[slot]);
                switch (kind)
                {
                    case HealKindBloodPotion:
                    case HealKindAmbergris:
                    {
                        long healHp = (maxReachableMaxHp * param) / 100L;
                        totalNonFjHealHp += healHp;
                        slotCapGrossCenti = Math.Min(nonFjHeadroomCenti, healHp * hpScale);
                        break;
                    }
                    case HealKindRegenPotion:
                    {
                        long otherRegen = totalRegenAll - param;
                        long maxMarginalRegenHp = TriangularLong(totalRegenAll) - TriangularLong(otherRegen);
                        slotCapGrossCenti = Math.Min(nonFjHeadroomCenti, maxMarginalRegenHp * hpScale);
                        break;
                    }
                    case HealKindFruitJuice:
                    {
                        long maxHpDeltaFirst = ComputeMaxHpTermCenti(clampedPlayerMaxHp + param, in policy)
                            - ComputeMaxHpTermCenti(clampedPlayerMaxHp, in policy);
                        long maxHpDeltaLast = ComputeMaxHpTermCenti(maxReachableMaxHp, in policy)
                            - ComputeMaxHpTermCenti(maxReachableMaxHp - param, in policy);
                        long maxHpMargin = Math.Max(maxHpDeltaFirst, maxHpDeltaLast);
                        slotCapGrossCenti = param * hpScale + maxHpMargin;
                        break;
                    }
                    default:
                        return false;
                }
            }

            long slotNet = slotCapGrossCenti - minSpend[slot];
            if (slotNet > 0L)
            {
                hasAnyPositiveNet = true;
                sumPositiveNet += slotNet;
            }
            if (slotNet > maxSingleSlotNet)
                maxSingleSlotNet = slotNet;
        }

        long maxReachableHp = Math.Min(maxReachableMaxHp, (long)playerHp + remFjGain + totalNonFjHealHp);
        long maxHpAndMeat = ComputeMaxHpAndPostHealCenti(maxReachableHp, maxReachableMaxHp, in policy);
        long upperBoundHpDeltaLong = maxHpAndMeat + maxNonMeatRelicCenti + replacementUpperCenti;
        long netAdjustment = minSubsetSize >= 1
            ? (hasAnyPositiveNet ? sumPositiveNet : maxSingleSlotNet)
            : sumPositiveNet;
        long upperBoundValueLong = baseNetHpDeltaCenti - currentNetPotionCostCenti + netAdjustment;

        if (!FitsIntCenti(upperBoundHpDeltaLong) || !FitsLongValue(upperBoundValueLong))
            return false;

        upperBoundHpDeltaCenti = (int)upperBoundHpDeltaLong;
        upperBoundValueCenti = upperBoundValueLong;
        minAddedPaidPotions = (byte)minSubsetSize;
        return true;
    }

    /// <summary>
    /// Returns <c>true</c> iff no clean route bounded by <paramref name="bound"/> can strictly beat
    /// <paramref name="incumbent"/> under <see cref="HotRouteQuality.Compare"/> across ALL comparator
    /// coordinates (<c>V</c>, <c>NetPersistentHpDeltaCenti</c>, strategy/growth goals, raw HP lost,
    /// total potions used, victory turn, and—unless <paramref name="allowScoreTie"/> is <c>true</c> for
    /// cross-member <see cref="HotRouteQuality.IsBetterAcrossMembers"/>—terminal <c>Score</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CannotBeat(
        in HotTrackUpperBound bound,
        in HotRouteKey incumbent,
        in HotSearchPolicy policy,
        bool allowScoreTie = false)
    {
        if (!bound.IsBounded)
            return false;
        if (!incumbent.Won || !incumbent.Survives || incumbent.DeathSaveUseCount != 0 || !incumbent.HasCentiPrecision)
            return false;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (incumbent.OutstandingStolen > 0 || incumbent.ForfeitsGold))
        {
            return false;
        }
        if (!HotPotionPolicy.SatisfiesHardConstraints(in incumbent, in policy))
            return false;

        if (bound.IsDead)
            return true;

        // Step 5a: unified economic value V
        long incV = (long)incumbent.NetPersistentHpDeltaCenti - incumbent.NetPotionOpportunityCostCenti;
        if (bound.MaxValueCenti < incV)
            return true;
        if (bound.MaxValueCenti > incV)
            return false;

        // Step 5b: persistent ending HP delta H
        if (bound.MaxNetHpDeltaCenti < incumbent.NetPersistentHpDeltaCenti)
            return true;
        if (bound.MaxNetHpDeltaCenti > incumbent.NetPersistentHpDeltaCenti)
            return false;

        // Step 6: strategy goals & realized growth count (P1-8)
        if (bound.HasUnboundedGrowthUpside || (policy.HasPotentialGrowthUpside && !policy.CanSubtreeBecomeBounded))
            return false;
        if ((bound.RequiresAllTargets || policy.HasAnyStrategyTargets) && !incumbent.AllStrategyTargetsSatisfied)
            return false;

        // Step 7: raw projected battle HP lost (ASC)
        if (bound.MinProjectedBattleHpLost > incumbent.ProjectedBattleHpLost)
            return true;
        if (bound.MinProjectedBattleHpLost < incumbent.ProjectedBattleHpLost)
            return false;

        // Step 8: total battle potions used (ASC)
        if (bound.MinProjectedBattlePotions > incumbent.ProjectedBattlePotionCount)
            return true;
        if (bound.MinProjectedBattlePotions < incumbent.ProjectedBattlePotionCount)
            return false;

        // Step 9: victory turn (ASC)
        if (bound.MinCombatEndedTurn > incumbent.CombatEndedTurn)
            return true;
        if (bound.MinCombatEndedTurn < incumbent.CombatEndedTurn)
            return false;

        // Step 10: remaining enemy HP (ASC) — e.g. primary enemy escapes while a minion remains alive
        if (bound.MinEnemyHp > incumbent.EnemyHp)
            return true;
        if (bound.MinEnemyHp < incumbent.EnemyHp)
            return false;

        // Step 11: terminal score (DESC) — only certified when allowScoreTie (cross-member) or Score bound <= incumbent.Score
        return allowScoreTie || bound.MaxVictoryScore <= incumbent.Score;
    }

    /// <summary>
    /// Same full-comparator dominance test as <see cref="CannotBeat"/> against a frozen <see cref="HotIncumbentBound"/>
    /// (used inside a <c>ZeroPaid</c> pass to stop early as soon as <c>ZeroPaid</c> is proven unable to beat
    /// an existing global overall incumbent).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CannotBeatBound(
        in HotTrackUpperBound bound,
        in HotIncumbentBound incumbent,
        in HotSearchPolicy policy,
        bool allowScoreTie = false)
    {
        if (!bound.IsBounded || !incumbent.HasCertifiedOverallBound)
            return false;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources && !incumbent.HasCleanTheftIncumbent)
            return false;
        if (bound.IsDead)
            return true;

        if (bound.MaxValueCenti < incumbent.BestOverallValueCenti)
            return true;
        if (bound.MaxValueCenti > incumbent.BestOverallValueCenti)
            return false;

        if (bound.MaxNetHpDeltaCenti < incumbent.BestOverallHpDeltaCenti)
            return true;
        if (bound.MaxNetHpDeltaCenti > incumbent.BestOverallHpDeltaCenti)
            return false;

        if (bound.HasUnboundedGrowthUpside || (policy.HasPotentialGrowthUpside && !policy.CanSubtreeBecomeBounded))
            return false;
        if ((bound.RequiresAllTargets || policy.HasAnyStrategyTargets) && !incumbent.BestOverallAllTargetsSatisfied)
            return false;

        if (bound.MinProjectedBattleHpLost > incumbent.BestOverallBattleHpLost)
            return true;
        if (bound.MinProjectedBattleHpLost < incumbent.BestOverallBattleHpLost)
            return false;

        if (bound.MinProjectedBattlePotions > incumbent.BestOverallPotionCount)
            return true;
        if (bound.MinProjectedBattlePotions < incumbent.BestOverallPotionCount)
            return false;

        if (bound.MinCombatEndedTurn > incumbent.BestOverallEndTurn)
            return true;
        if (bound.MinCombatEndedTurn < incumbent.BestOverallEndTurn)
            return false;

        if (bound.MinEnemyHp > incumbent.BestOverallEnemyHp)
            return true;
        if (bound.MinEnemyHp < incumbent.BestOverallEnemyHp)
            return false;

        return allowScoreTie || bound.MaxVictoryScore == long.MinValue;
    }

    /// <summary>
    /// Checks whether a clean 0-paid victory <paramref name="key"/> achieves the exact static
    /// <c>ZeroPaid</c> ceiling across all economic and tie-break coordinates (Steps 1–10: <c>V</c>, <c>H</c>,
    /// strategy/growth goals, zero raw HP loss, minimum required potions, start-turn victory, and zero remaining enemy HP).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MeetsStaticZeroPaidCeiling(in HotRouteKey key, in HotSearchPolicy policy)
    {
        if (!key.HasCentiPrecision || policy.InitialPlayerMaxHp <= 0)
        {
            return key.ProjectedBattleHpLost <= policy.BattleHpLostSoFar
                && key.ProjectedBattlePotionCount <= policy.BattlePotionsUsedSoFar + policy.MinimumRequiredPotionUses
                && key.CombatEndedTurn <= policy.StartTurnNumber
                && key.EnemyHp <= 0
                && !policy.HasPotentialGrowthUpside
                && !policy.HasNonPotionNonDeathSaveHealOrUnknown
                && !policy.HasForcedOrZeroCostHealOrUnknownPotion
                && !((policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu);
        }

        HotTrackUpperBound zeroCeiling = ComputeStaticZeroPaidCeiling(in policy);
        return zeroCeiling.IsBounded && CannotBeat(in zeroCeiling, in key, in policy, allowScoreTie: true);
    }

    /// <summary>
    /// Computes a sound full-comparator <see cref="HotTrackUpperBound"/> on the <c>ZeroPaid</c> track
    /// (<c>OptionalPaidPotionCount == 0</c>) for an ongoing, victory, or defeat node/choice state.
    /// Returns <see cref="HotTrackUpperBound.Dead"/> for provably infeasible clean <c>ZeroPaid</c> routes
    /// and <see cref="HotTrackUpperBound.Unbounded"/> whenever no finite bound can be guaranteed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotTrackUpperBound ComputeZeroPaidTrackNodeBound(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        byte optionalPaidPotionCount,
        int hpLost,
        int potionCount,
        int turn,
        bool forfeitsGold,
        int outstandingStolen,
        bool isVictory,
        bool isDefeatOrEventDefeat,
        int enemyHp,
        long score,
        in HotSearchPolicy policy,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool playerMaxHpOverflowed = false,
        int currentExplicitPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0,
        int nodeGrowthRewardCount = 0)
    {
        if (isDefeatOrEventDefeat || deathSaveUseCount > 0 || optionalPaidPotionCount > 0)
            return HotTrackUpperBound.Dead;
        if (isVictory && playerHp <= 0)
            return HotTrackUpperBound.Dead;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (forfeitsGold || (isVictory && outstandingStolen > 0)))
        {
            return HotTrackUpperBound.Dead;
        }
        if (playerMaxHpOverflowed)
            return HotTrackUpperBound.Unbounded;

        if (!TryComputeNodeTerminalUpperBound(
                playerHp: playerHp,
                playerMaxHp: playerMaxHp,
                deathSaveUseCount: deathSaveUseCount,
                potionInventoryCreditHp: potionInventoryCreditHp,
                emptyPotionSlots: emptyPotionSlots,
                potionMask: potionMask,
                currentNetPotionCostCenti: 0,
                allowPaidOptionalPotions: false,
                in policy,
                out long nodeMaxV,
                out int nodeMaxHpDelta,
                activeRegenStacks: activeRegenStacks,
                combatGeneratedPotionMask: combatGeneratedPotionMask,
                isVictory: isVictory,
                currentExplicitPotionCount: currentExplicitPotionCount,
                currentOptionalPaidPotionCount: optionalPaidPotionCount,
                maxPotionUses: maxPotionUses,
                maxOptionalPaidPotions: maxOptionalPaidPotions,
                subtreeHazards: subtreeHazards,
                nodeGrowthHpCredit: nodeGrowthHpCredit,
                nodeAlchemizeCount: nodeAlchemizeCount))
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (nodeMaxV == long.MinValue)
            return HotTrackUpperBound.Dead;

        bool nodeScanned = (subtreeHazards & HotSubtreeHazardFlags.Scanned) != 0;
        bool nodeHasGrowthUpside = nodeScanned
            ? ((subtreeHazards & HotSubtreeHazardFlags.GrowthUpside) != 0
                || nodeGrowthHpCredit > 0
                || nodeGrowthRewardCount > 0
                || policy.HasPureGrowthTargets)
            : policy.HasPotentialGrowthUpside;
        int minHpLost = (int)Math.Min(int.MaxValue, (long)policy.BattleHpLostSoFar + hpLost);
        int minZeroPotions = (int)Math.Min(
            int.MaxValue,
            (long)policy.BattlePotionsUsedSoFar + Math.Max(potionCount, policy.MinimumRequiredPotionUses));
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: nodeMaxV,
            maxNetHpDeltaCenti: nodeMaxHpDelta,
            requiresAllTargets: policy.HasAnyStrategyTargets,
            hasUnboundedGrowthUpside: nodeHasGrowthUpside,
            minProjectedBattleHpLost: minHpLost,
            minProjectedBattlePotions: minZeroPotions,
            minCombatEndedTurn: turn,
            minEnemyHp: isVictory ? enemyHp : 0,
            maxVictoryScore: isVictory ? score : long.MaxValue);
    }

    /// <summary>
    /// Computes a sound full-comparator <see cref="HotTrackUpperBound"/> on the <c>Paid</c> track
    /// (<c>OptionalPaidPotionCount &gt;= 1</c>) for an ongoing, victory, or defeat node/choice state.
    /// Returns <see cref="HotTrackUpperBound.Dead"/> for provably infeasible clean <c>Paid</c> routes
    /// and <see cref="HotTrackUpperBound.Unbounded"/> whenever no finite bound can be guaranteed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotTrackUpperBound ComputePaidTrackNodeBound(
        int playerHp,
        int playerMaxHp,
        byte deathSaveUseCount,
        int potionInventoryCreditHp,
        byte emptyPotionSlots,
        ushort potionMask,
        byte optionalPaidPotionCount,
        int potionStrategicCost,
        int hpLost,
        int potionCount,
        int turn,
        bool forfeitsGold,
        int outstandingStolen,
        bool isVictory,
        bool isDefeatOrEventDefeat,
        int enemyHp,
        long score,
        in HotSearchPolicy policy,
        int activeRegenStacks = -1,
        ushort combatGeneratedPotionMask = 0,
        bool playerMaxHpOverflowed = false,
        int currentExplicitPotionCount = -1,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1,
        HotSubtreeHazardFlags subtreeHazards = HotSubtreeHazardFlags.None,
        int nodeGrowthHpCredit = 0,
        ushort nodeAlchemizeCount = 0,
        int nodeGrowthRewardCount = 0)
    {
        if (isDefeatOrEventDefeat || deathSaveUseCount > 0)
            return HotTrackUpperBound.Dead;
        if (isVictory && (playerHp <= 0 || optionalPaidPotionCount == 0))
            return HotTrackUpperBound.Dead;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (forfeitsGold || (isVictory && outstandingStolen > 0)))
        {
            return HotTrackUpperBound.Dead;
        }
        if (playerMaxHpOverflowed)
            return HotTrackUpperBound.Unbounded;

        int nodeNetPotionCost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            potionStrategicCost, optionalPaidPotionCount, in policy);
        if (!TryComputeNodePaidTrackUpperBoundWithMinPotions(
                playerHp: playerHp,
                playerMaxHp: playerMaxHp,
                deathSaveUseCount: deathSaveUseCount,
                potionInventoryCreditHp: potionInventoryCreditHp,
                emptyPotionSlots: emptyPotionSlots,
                potionMask: potionMask,
                optionalPaidPotionCount: optionalPaidPotionCount,
                currentNetPotionCostCenti: nodeNetPotionCost,
                in policy,
                out long nodeMaxV,
                out int nodeMaxHpDelta,
                out byte minAddedPaidPotions,
                activeRegenStacks: activeRegenStacks,
                combatGeneratedPotionMask: combatGeneratedPotionMask,
                isVictory: isVictory,
                currentExplicitPotionCount: currentExplicitPotionCount,
                maxPotionUses: maxPotionUses,
                maxOptionalPaidPotions: maxOptionalPaidPotions,
                subtreeHazards: subtreeHazards,
                nodeGrowthHpCredit: nodeGrowthHpCredit,
                nodeAlchemizeCount: nodeAlchemizeCount))
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (nodeMaxV == long.MinValue)
            return HotTrackUpperBound.Dead;

        int trackFloorPotions = Math.Max(
            policy.MinimumRequiredPotionUses,
            policy.ForcedDirectiveCount + 1);
        int minNodePaidPots;
        if (isVictory)
        {
            minNodePaidPots = Math.Max(potionCount, trackFloorPotions);
        }
        else
        {
            int remForced = System.Numerics.BitOperations.PopCount(
                (uint)(policy.ForcedPotionSlotMask & ~potionMask));
            int minAddedTotal = remForced + (optionalPaidPotionCount > 0
                ? (int)minAddedPaidPotions
                : Math.Max(1, (int)minAddedPaidPotions));
            minNodePaidPots = Math.Max(potionCount + minAddedTotal, trackFloorPotions);
        }
        bool nodeScanned = (subtreeHazards & HotSubtreeHazardFlags.Scanned) != 0;
        bool nodeHasGrowthUpside = nodeScanned
            ? ((subtreeHazards & HotSubtreeHazardFlags.GrowthUpside) != 0
                || nodeGrowthHpCredit > 0
                || nodeGrowthRewardCount > 0
                || policy.HasPureGrowthTargets)
            : policy.HasPotentialGrowthUpside;
        int minHpLost = (int)Math.Min(int.MaxValue, (long)policy.BattleHpLostSoFar + hpLost);
        int minPaidPotions = (int)Math.Min(
            int.MaxValue,
            (long)policy.BattlePotionsUsedSoFar + minNodePaidPots);
        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: nodeMaxV,
            maxNetHpDeltaCenti: nodeMaxHpDelta,
            requiresAllTargets: policy.HasAnyStrategyTargets,
            hasUnboundedGrowthUpside: nodeHasGrowthUpside,
            minProjectedBattleHpLost: minHpLost,
            minProjectedBattlePotions: minPaidPotions,
            minCombatEndedTurn: turn,
            minEnemyHp: isVictory ? enemyHp : 0,
            maxVictoryScore: isVictory ? score : long.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotTrackUpperBound ComputeZeroPaidTrackNodeBound(
        in HotSearchNode node,
        in HotSearchPolicy policy,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        HotSubtreeHazardFlags nodeHazards = (HotSubtreeHazardFlags)node.SubtreeHazardFlags;
        bool nodeScanned = (nodeHazards & HotSubtreeHazardFlags.Scanned) != 0;
        int nodeRegenStacks = nodeScanned
            ? ((nodeHazards & HotSubtreeHazardFlags.ActiveRegenPower) != 0 ? 1 : 0)
            : -1;
        ushort nodeCombatGenMask = (nodeHazards & HotSubtreeHazardFlags.LiveCombatGeneratedPotion) != 0
            ? (ushort)1
            : (ushort)0;
        return ComputeZeroPaidTrackNodeBound(
            playerHp: node.PlayerHp,
            playerMaxHp: Math.Max(1, policy.InitialPlayerMaxHp - node.PlayerMaxHpDelta),
            deathSaveUseCount: node.DeathSaveUseCount,
            potionInventoryCreditHp: node.PotionInventoryCreditHp,
            emptyPotionSlots: node.EmptyPotionSlots,
            potionMask: node.PotionMask,
            optionalPaidPotionCount: node.OptionalPaidPotionCount,
            hpLost: node.HpLost,
            potionCount: node.PotionCount,
            turn: node.Turn,
            forfeitsGold: (node.Flags & HotNodeFlags.ForfeitsGold) != 0,
            outstandingStolen: node.OutstandingStolen,
            isVictory: node.IsVictory,
            isDefeatOrEventDefeat: node.IsDefeat || node.IsEventDefeat,
            enemyHp: node.EnemyHp,
            score: node.Score,
            in policy,
            activeRegenStacks: nodeRegenStacks,
            combatGeneratedPotionMask: nodeCombatGenMask,
            playerMaxHpOverflowed: node.PlayerMaxHpDelta == short.MinValue,
            currentExplicitPotionCount: node.ExplicitPotionCount,
            maxPotionUses: maxPotionUses,
            maxOptionalPaidPotions: maxOptionalPaidPotions,
            subtreeHazards: nodeHazards,
            nodeGrowthHpCredit: node.GrowthHpCredit,
            nodeAlchemizeCount: node.AlchemizeCount,
            nodeGrowthRewardCount: node.GrowthRewardCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotTrackUpperBound ComputePaidTrackNodeBound(
        in HotSearchNode node,
        in HotSearchPolicy policy,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        HotSubtreeHazardFlags nodeHazards = (HotSubtreeHazardFlags)node.SubtreeHazardFlags;
        bool nodeScanned = (nodeHazards & HotSubtreeHazardFlags.Scanned) != 0;
        int nodeRegenStacks = nodeScanned
            ? ((nodeHazards & HotSubtreeHazardFlags.ActiveRegenPower) != 0 ? 1 : 0)
            : -1;
        ushort nodeCombatGenMask = (nodeHazards & HotSubtreeHazardFlags.LiveCombatGeneratedPotion) != 0
            ? (ushort)1
            : (ushort)0;
        return ComputePaidTrackNodeBound(
            playerHp: node.PlayerHp,
            playerMaxHp: Math.Max(1, policy.InitialPlayerMaxHp - node.PlayerMaxHpDelta),
            deathSaveUseCount: node.DeathSaveUseCount,
            potionInventoryCreditHp: node.PotionInventoryCreditHp,
            emptyPotionSlots: node.EmptyPotionSlots,
            potionMask: node.PotionMask,
            optionalPaidPotionCount: node.OptionalPaidPotionCount,
            potionStrategicCost: node.PotionStrategicCost,
            hpLost: node.HpLost,
            potionCount: node.PotionCount,
            turn: node.Turn,
            forfeitsGold: (node.Flags & HotNodeFlags.ForfeitsGold) != 0,
            outstandingStolen: node.OutstandingStolen,
            isVictory: node.IsVictory,
            isDefeatOrEventDefeat: node.IsDefeat || node.IsEventDefeat,
            enemyHp: node.EnemyHp,
            score: node.Score,
            in policy,
            activeRegenStacks: nodeRegenStacks,
            combatGeneratedPotionMask: nodeCombatGenMask,
            playerMaxHpOverflowed: node.PlayerMaxHpDelta == short.MinValue,
            currentExplicitPotionCount: node.ExplicitPotionCount,
            maxPotionUses: maxPotionUses,
            maxOptionalPaidPotions: maxOptionalPaidPotions,
            subtreeHazards: nodeHazards,
            nodeGrowthHpCredit: node.GrowthHpCredit,
            nodeAlchemizeCount: node.AlchemizeCount,
            nodeGrowthRewardCount: node.GrowthRewardCount);
    }
}
