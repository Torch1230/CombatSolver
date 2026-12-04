using System.Runtime.CompilerServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Potions;

namespace CombatSolver.HotSearch;

/// <summary>Root-slot legality, active potion spend, and persistent belt valuation.</summary>
internal static class HotPotionPolicy
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotCustomPotionId ResolvePotionId(HotPotionDef def)
        => def.PotionId != HotCustomPotionId.None
            ? def.PotionId
            : HotPotionCatalog.FindByEntry(def.Entry);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDefCombatUsable(HotPotionDef def)
    {
        HotCustomPotionId id = ResolvePotionId(def);
        return id != HotCustomPotionId.None
            ? HotPotionCatalog.Get(id).IsCombatUsable
            : def.IsCombatUsable;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HpSavedWholeHp(in HotRouteKey baseline, in HotRouteKey candidate)
    {
        if (baseline.HasCentiPrecision && candidate.HasCentiPrecision)
        {
            long deltaCenti = (long)candidate.NetPersistentHpDeltaCenti - baseline.NetPersistentHpDeltaCenti;
            return deltaCenti > 0L ? (int)Math.Min((deltaCenti + 50L) / HotSearchConstants.HpFixedScale, int.MaxValue) : 0;
        }
        return Math.Max(0, baseline.StrategicHpDeficit - candidate.StrategicHpDeficit);
    }

    /// <summary>
    /// Builds a root-frozen strategic HP cost array indexed by potion slot (<c>0..HotLimits.MaxPotions-1</c>).
    /// Empty slots are initialized to <c>-1</c> sentinel (never <c>0</c>) so mid-combat generated potions
    /// can never accidentally inherit stale root costs.
    /// </summary>
    public static short[] BuildRootSlotCosts(
        CombatRootSnapshot root,
        in CombatHotState rootState,
        HotRules rules,
        PotionHpThresholds? thresholds = null)
    {
        short[] costs = new short[HotLimits.MaxPotions];
        Array.Fill(costs, (short)-1);

        PotionHpThresholds effectiveThresholds = thresholds ?? PotionHpThresholds.Default;
        bool hasRenewableRock = root.HasRenewablePotionShapedRock || rules.HasRenewablePotionShapedRock;
        int initialMaxHp = Math.Max(1, rootState.Player.MaxHp > 0 ? rootState.Player.MaxHp : root.InitialPlayerMaxHp);
        int slotCount = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);

        for (int slot = 0; slot < slotCount; slot++)
        {
            ushort defId = rootState.Potions[slot];
            if (defId == 0 || defId >= rules.Potions.Length)
                continue;

            costs[slot] = ComputePotionDefCost(
                rules.Potions[defId],
                hasRenewableRock,
                initialMaxHp,
                effectiveThresholds);
        }

        return costs;
    }

    /// <summary>
    /// Legacy 2-argument catalog cost lookup retained for <c>HotPlanMaterializer</c> telemetry compatibility.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short ComputePotionDefCost(HotPotionDef def, bool hasRenewablePotionShapedRock)
        => ComputePotionDefCost(def, hasRenewablePotionShapedRock, initialPlayerMaxHp: 0, PotionHpThresholds.Default);

    public static short ComputePotionDefCost(
        HotPotionDef def,
        bool hasRenewablePotionShapedRock,
        int initialPlayerMaxHp,
        PotionHpThresholds thresholds)
    {
        HotCustomPotionId id = ResolvePotionId(def);
        if (PotionValuationRegistry.HasZeroCarryValue(id, def.Rarity))
            return 0;

        string entry = string.IsNullOrEmpty(def.Entry) && id != HotCustomPotionId.None
            ? HotPotionCatalog.Get(id).Entry : def.Entry;
        if (!string.IsNullOrEmpty(entry) && thresholds.TryGetOverride(entry, out int overrideHp))
            return (short)overrideHp;

        int cost = id == HotCustomPotionId.None && def.StrategicHpCost > 0
            ? def.StrategicHpCost : PotionValuationRegistry.DefaultCarryHp(id, initialPlayerMaxHp);
        return (short)Math.Min(cost, short.MaxValue);
    }

    internal static int ComputePotionSpendHp(
        in CombatHotState before, in CombatHotState after, int slot, HotRules rules,
        ReadOnlySpan<short> rootCosts, in HotSearchPolicy policy)
    {
        ushort defId = before.Potions[slot];
        HotPotionDef def = rules.Potions[defId];
        HotCustomPotionId id = ResolvePotionId(def);
        ushort bit = (ushort)(1 << slot);
        bool generated = (before.CombatGeneratedPotionMask & bit) != 0;
        if (PotionValuationRegistry.HasZeroCarryValue(id, def.Rarity) || (!generated && (policy.ForcedPotionSlotMask & bit) != 0))
            return 0;

        int carry = policy.PotionCarryHp[defId];
        string entry = string.IsNullOrEmpty(def.Entry) && id != HotCustomPotionId.None
            ? HotPotionCatalog.Get(id).Entry
            : def.Entry;
        int overrideHp = 0;
        bool overridden = !string.IsNullOrEmpty(entry) && policy.PotionThresholds.TryGetOverride(entry, out overrideHp);
        int cost = generated
            ? (overridden ? overrideHp : carry)
            : rootCosts[slot];
        if (!overridden)
        {
            switch (id)
            {
                case HotCustomPotionId.Ambergris:
                    cost = Math.Max(cost, before.Player.MaxHp / 2 + 1);
                    break;
                case HotCustomPotionId.BloodPotion:
                    cost = Math.Max(12, before.Player.MaxHp / 5 + 2);
                    break;
                case HotCustomPotionId.RegenPotion:
                    int stacks = HotCombatEngine.GetPowerAmountById(in before, rules, 0, HotPowerId.RegenPower);
                    cost = Math.Max(22, 5 * Math.Max(0, stacks) + 16);
                    break;
                case HotCustomPotionId.EntropicBrew:
                    int k = 1;
                    int outputHp = 0;
                    for (int i = 0; i < before.PotionSlotCount; i++)
                    {
                        if (i != slot && before.Potions[i] != 0)
                            continue;
                        if (i != slot)
                            k++;
                        if ((after.CombatGeneratedPotionMask & (1 << i)) != 0)
                            outputHp += policy.PotionCarryHp[after.Potions[i]];
                    }
                    cost = Math.Max(18, Math.Max(9 * k, outputHp + 1));
                    break;
            }
        }

        return generated ? Math.Max(0, cost - carry) : cost;
    }

    internal static int ForcedShadowCostCenti(in CombatHotState state, in HotSearchPolicy policy)
    {
        int spentHp = 0;
        uint mask = policy.ForcedPotionSlotMask;
        while (mask != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            ushort original = policy.ForcedRootPotionDefs[slot];
            if (state.Potions[slot] != original || (state.CombatGeneratedPotionMask & (1 << slot)) != 0)
                spentHp += policy.PotionCarryHp[original];
        }
        return spentHp * (HotSearchConstants.HpFixedScale / 2);
    }

    internal static int InventoryCreditHp(in CombatHotState state, int emptySlots, in HotSearchPolicy policy)
    {
        if (policy.EncounterBossHpRelief == BossHpRelief.RunEnding)
            return 0;

        int credit = 0;
        uint mask = state.CombatGeneratedPotionMask;
        while (mask != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            credit += policy.PotionCarryHp[state.Potions[slot]];
        }

        if (state.TerminalOutcome == HotCombatOutcome.Victory)
            credit += ((emptySlots > 0 ? 1 : 0) - (policy.EmptyRootPotionSlots > 0 ? 1 : 0))
                * policy.ReplacementHpCredit;
        return credit;
    }

    /// <summary>
    /// Returns <c>true</c> when a combat-generated potion may be drunk beyond a restricted
    /// <paramref name="maxOptionalPaidPotions"/> (&gt;= 1) cap because a root <c>EntropicBrew</c>
    /// has already been consumed on this path (preventing 1-potion tier deadlock on newly rolled outputs
    /// while remaining governed by actual strategic cost cap, <c>maxPotionUses</c>, and <c>V(route)</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanUseEntropicGeneratedBeyondPaidCap(
        in CombatHotState state,
        ushort currentPotionMask,
        in HotSearchPolicy policy,
        int maxOptionalPaidPotions)
        => maxOptionalPaidPotions >= 1
            && state.CombatGeneratedPotionMask != 0
            && (currentPotionMask & policy.EntropicBrewSlotMask) != 0;

    /// <summary>
    /// Fast O(1) legality + cost classification for a manual potion use at <paramref name="slot"/>,
    /// distinguishing original root potions from mid-combat generated potions via
    /// <see cref="CombatHotState.CombatGeneratedPotionMask"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryClassifyPotionUseForPass(
        in CombatHotState state,
        int slot,
        ushort potionDefId,
        HotRules rules,
        short[] rootPotionCosts,
        in HotSearchPolicy policy,
        bool allowPaidOptionalPotions,
        bool allowZeroCostOptionalPotions,
        bool allowForcedPotions,
        int currentExplicitPotionCount,
        int maxPotionUses,
        out bool isGenerated,
        out bool isForced,
        out short optionalPaidCostDelta,
        out byte optionalPaidCountDelta,
        out ushort rootPotionSlotBit,
        int currentOptionalPaidPotionCount = 0,
        int maxOptionalPaidPotions = -1,
        int currentPotionStrategicCost = 0,
        int maxOptionalPotionStrategicCost = -1,
        ushort currentPotionMask = 0)
    {
        isGenerated = false;
        isForced = false;
        optionalPaidCostDelta = 0;
        optionalPaidCountDelta = 0;
        rootPotionSlotBit = 0;

        if ((uint)slot >= HotLimits.MaxPotions || (uint)slot >= (uint)state.PotionSlotCount)
            return false;
        if (maxPotionUses >= 0 && currentExplicitPotionCount >= maxPotionUses)
            return false;
        if (potionDefId == 0 || potionDefId >= rules.Potions.Length)
            return false;

        HotPotionDef pDef = rules.Potions[potionDefId];
        if (!IsDefCombatUsable(pDef))
            return false;

        ushort slotBit = (ushort)(1 << slot);
        isGenerated = (state.CombatGeneratedPotionMask & slotBit) != 0;

        if (isGenerated)
        {
            if (PotionValuationRegistry.HasZeroCarryValue(ResolvePotionId(pDef), pDef.Rarity))
                return allowZeroCostOptionalPotions;
            if (!allowPaidOptionalPotions)
                return false;
            if (maxOptionalPaidPotions >= 0
                && currentOptionalPaidPotionCount >= maxOptionalPaidPotions
                && !CanUseEntropicGeneratedBeyondPaidCap(in state, currentPotionMask, in policy, maxOptionalPaidPotions))
            {
                return false;
            }
            optionalPaidCountDelta = 1;
            return true;
        }

        // Original root potion at slot: respect root Disabled/Forced masks and root cost.
        if ((policy.DisabledPotionSlotMask & slotBit) != 0)
            return false;

        rootPotionSlotBit = slotBit;
        isForced = (policy.ForcedPotionSlotMask & slotBit) != 0;
        if (isForced)
        {
            // Forced root potion: 0 optional opportunity cost!
            return allowForcedPotions;
        }

        short slotCost = (uint)slot < (uint)rootPotionCosts.Length && rootPotionCosts[slot] >= 0
            ? rootPotionCosts[slot]
            : ComputePotionDefCost(pDef, policy.HasRenewablePotionShapedRock, policy.InitialPlayerMaxHp, policy.PotionThresholds);

        if (PotionValuationRegistry.HasZeroCarryValue(ResolvePotionId(pDef), pDef.Rarity))
            return allowZeroCostOptionalPotions;

        if (!allowPaidOptionalPotions)
            return false;
        if (maxOptionalPaidPotions >= 0 && currentOptionalPaidPotionCount >= maxOptionalPaidPotions)
            return false;
        if (maxOptionalPotionStrategicCost >= 0 && currentPotionStrategicCost + slotCost > maxOptionalPotionStrategicCost)
            return false;

        optionalPaidCostDelta = slotCost;
        optionalPaidCountDelta = 1;
        return true;
    }

    /// <summary>
    /// Post-step optional potion strategic cost cap check using actual realized spend from
    /// <see cref="ComputePotionSpendHp"/>. Forced slots and zero-carry potions pass
    /// <paramref name="optionalPaidCountDelta"/> == 0 and are never rejected.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ExceedsOptionalPotionStrategicCostCap(
        int currentPotionStrategicCost,
        int potionCostDelta,
        byte optionalPaidCountDelta,
        int maxOptionalPotionStrategicCost)
        => maxOptionalPotionStrategicCost >= 0
            && optionalPaidCountDelta > 0
            && currentPotionStrategicCost + potionCostDelta > maxOptionalPotionStrategicCost;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyEmptyPotionSlot(in CombatHotState s)
    {
        int slotCount = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        for (int i = 0; i < slotCount; i++)
        {
            if (s.Potions[i] == 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Sound pre-expansion hygiene: returns <c>true</c> only when using <paramref name="def"/> in
    /// <paramref name="s"/> is provably a zero-effect no-op, retaining the action whenever it can
    /// advance a hard potion constraint (<c>Force</c> / <c>RequireAtLeastOne</c>), improve belt
    /// replacement/procure credit on a full belt, or trigger any potion/empty-hand/heal hook.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsProvableNoOpPotionUse(
        in CombatHotState s,
        HotPotionDef def,
        bool isForced,
        in HotSearchPolicy policy,
        HotRules? rules = null,
        int currentExplicitPotionCount = 0)
    {
        if (isForced || policy.HasOnPotionUsedRelic)
            return false;

        if (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
            && currentExplicitPotionCount < policy.MinimumRequiredPotionUses)
        {
            return false;
        }

        bool beltFullNow = s.PotionSlotCount > 0 && !HasAnyEmptyPotionSlot(in s);
        if (beltFullNow && policy.ReplacementHpCredit > 0)
            return false;

        if (!policy.HasSozu
            && (policy.HasPaidEntropicBrew
                || policy.HasForcedEntropicBrew
                || policy.HasAlchemizeInDeck
                || (s.CombatGeneratedPotionMask != 0 && HasLiveGeneratedPotionGenerator(in s, rules))))
        {
            return false;
        }

        if (rules != null
            && s.HandCount == 0
            && (s.DrawCount > 0 || s.DiscardCount > 0)
            && rules.HasRelic(HotRelicId.UnceasingTop))
        {
            return false;
        }

        HotCustomPotionId id = ResolvePotionId(def);
        return id switch
        {
            HotCustomPotionId.Fortifier => s.Player.Block <= 0,
            HotCustomPotionId.BloodPotion => s.Player.CurrentHp >= s.Player.MaxHp
                && (s.ActiveHookMask & ((ulong)HotHookMask.ModifyHealAmount | (ulong)HotHookMask.AfterHeal)) == 0,
            HotCustomPotionId.DropletOfPrecognition => s.DrawCount == 0,
            HotCustomPotionId.LiquidMemories => s.DiscardCount == 0,
            HotCustomPotionId.TouchOfInsanity => s.HandCount == 0,
            HotCustomPotionId.GamblersBrew => s.HandCount == 0,
            HotCustomPotionId.Ashwater => s.HandCount == 0,
            HotCustomPotionId.SwiftPotion => s.DrawCount == 0 && s.DiscardCount == 0,
            HotCustomPotionId.DistilledChaos => s.DrawCount == 0 && s.DiscardCount == 0,
            HotCustomPotionId.BlessingOfTheForge => IsHandAllUpgraded(in s, rules),
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHandAllUpgraded(in CombatHotState s, HotRules? rules)
    {
        int handCount = s.HandCount;
        if (handCount == 0)
            return true;
        if (rules == null)
            return false;
        HotCardDef[] cards = rules.Cards;
        for (int i = 0; i < handCount; i++)
        {
            ref readonly HotCard card = ref s.Cards[i];
            if (card.CardDefId != 0
                && card.CardDefId < cards.Length
                && card.UpgradeLevel < cards[card.CardDefId].MaxUpgradeLevel)
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasLiveGeneratedPotionGenerator(in CombatHotState s, HotRules? rules)
    {
        if (rules == null)
            return true;
        uint mask = s.CombatGeneratedPotionMask;
        int slotCount = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        while (mask != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            if (slot >= slotCount)
                continue;
            ushort defId = s.Potions[slot];
            if (defId == 0 || defId >= rules.Potions.Length)
                continue;
            HotPotionDef pDef = rules.Potions[defId];
            if (pDef.CanGenerateUnknown || ResolvePotionId(pDef) == HotCustomPotionId.EntropicBrew)
                return true;
        }
        return false;
    }

    public static int ComputeNetPotionOpportunityCostCenti(
        int optionalPaidRawHpCost, int optionalPaidCount, int alchemizeCount, int endEmptyPotionSlots,
        in HotSearchPolicy policy)
        => ComputeNetPotionOpportunityCostCenti(optionalPaidRawHpCost, optionalPaidCount, in policy);

    public static int ComputeNetPotionOpportunityCostCenti(
        int optionalPaidRawHpCost, int optionalPaidCount, in HotSearchPolicy policy)
    {
        long cost = policy.EncounterBossHpRelief == BossHpRelief.RunEnding
            ? (long)Math.Max(0, optionalPaidCount) * HotSearchConstants.RunEndingPotionTieBreakCenti
            : (long)Math.Max(0, optionalPaidRawHpCost) * HotSearchConstants.HpFixedScale;
        return (int)Math.Min(cost, int.MaxValue);
    }

    /// <summary>
    /// Enforces ONLY hard constraints (forced root potion slots, Disabled, RequireAtLeastOne).
    /// Smart potion trade-offs are governed purely by the unified economic objective
    /// <c>V(route) = NetPersistentHpDelta - NetPotionOpportunityCost</c> — zero post-hoc vetoes!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SatisfiesHardConstraints(
        in HotRouteKey candidate,
        in HotSearchPolicy policy)
    {
        if (policy.ForcedPotionSlotMask != 0
            && (candidate.PotionMask & policy.ForcedPotionSlotMask) != policy.ForcedPotionSlotMask)
        {
            return false;
        }

        return policy.EffectivePotionPolicy switch
        {
            SolverPotionPolicy.Disabled => candidate.OptionalPaidPotionCount == 0
                && candidate.ExplicitPotionCount <= policy.ForcedDirectiveCount,
            SolverPotionPolicy.RequireAtLeastOne => candidate.ExplicitPotionCount >= policy.MinimumRequiredPotionUses,
            _ => true,
        };
    }

    /// <summary>
    /// Exact sound Stage 2 trigger: returns <c>false</c> ONLY when no optional paid potion can possibly
    /// beat Stage 1's <paramref name="baseline"/> under the unified objective <c>V(route)</c>.
    /// </summary>
    public static bool ShouldRunSmartPotionPass(
        in HotRouteKey baseline,
        in HotSearchPolicy policy)
    {
        CombatHotState dummyRoot = default;
        return ShouldRunSmartPotionPassCore(in baseline, in policy, rootPotionCosts: null, hasRootState: false, in dummyRoot, rules: null);
    }

    public static bool ShouldRunSmartPotionPass(
        in HotRouteKey baseline,
        in HotSearchPolicy policy,
        short[]? rootPotionCosts,
        in CombatHotState rootState,
        HotRules? rules)
        => ShouldRunSmartPotionPassCore(in baseline, in policy, rootPotionCosts, hasRootState: rules != null, in rootState, rules);

    private static bool ShouldRunSmartPotionPassCore(
        in HotRouteKey baseline,
        in HotSearchPolicy policy,
        short[]? rootPotionCosts,
        bool hasRootState,
        in CombatHotState rootState,
        HotRules? rules)
    {
        if (policy.EffectivePotionPolicy != SolverPotionPolicy.Smart)
            return false;
        if ((policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu)
            return true;
        bool canUseFreePotion = policy.ZeroCostOptionalPotionCount > 0 || policy.CanGenerateRockAtTurnSetup;
        if (policy.PaidOptionalPotionCount == 0 && !canUseFreePotion)
            return false;

        if (!baseline.Won || !baseline.Survives || baseline.DeathSaveUseCount > 0)
            return true;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (baseline.OutstandingStolen > 0 || baseline.ForfeitsGold))
        {
            return true;
        }
        if (policy.ForcedPotionSlotMask != 0
            && (baseline.PotionMask & policy.ForcedPotionSlotMask) != policy.ForcedPotionSlotMask)
        {
            return true;
        }

        if (canUseFreePotion && (baseline.ProjectedBattleHpLost > policy.BattleHpLostSoFar
            || baseline.StrategicHpDeficit > 0
            || baseline.EnemyHp > 0
            || !baseline.AllStrategyTargetsSatisfied || policy.HasNonPotionHealOrUnknownGeneration
            || policy.HasPotentialGrowthUpside
            || (baseline.EmptyPotionSlots == 0 && policy.BaseReplacementCreditCenti > 0)))
            return true;

        return CanAnyPaidPotionImproveOnCore(in baseline, in policy, rootPotionCosts, hasRootState, in rootState, rules);
    }

    /// <summary>
    /// Sound upper-bound check: returns <c>true</c> if any allowed paid optional root potion could
    /// theoretically produce <c>PersistentHpGain &gt;= MinNetOptionalPotionCost</c> relative to
    /// <paramref name="key"/> (accounting for blocked damage, bounded remaining heal-potion capacity,
    /// unrealized strategy targets, end-of-combat inventory, and FruitJuice permanent MaxHP).
    /// </summary>
    public static bool CanAnyPaidPotionImproveOn(
        in HotRouteKey key,
        in HotSearchPolicy policy)
    {
        CombatHotState dummyRoot = default;
        return CanAnyPaidPotionImproveOnCore(in key, in policy, rootPotionCosts: null, hasRootState: false, in dummyRoot, rules: null);
    }

    public static bool CanAnyPaidPotionImproveOn(
        in HotRouteKey key,
        in HotSearchPolicy policy,
        short[]? rootPotionCosts,
        in CombatHotState rootState,
        HotRules? rules)
        => CanAnyPaidPotionImproveOnCore(in key, in policy, rootPotionCosts, hasRootState: rules != null, in rootState, rules);

    private static bool CanAnyPaidPotionImproveOnCore(
        in HotRouteKey key,
        in HotSearchPolicy policy,
        short[]? rootPotionCosts,
        bool hasRootState,
        in CombatHotState rootState,
        HotRules? rules)
    {
        ushort remainingPaidMask = (ushort)(policy.PaidOptionalSlotMask & ~key.PotionMask);
        if ((policy.HasAlchemizeInDeck || policy.HasForcedEntropicBrew) && !policy.HasSozu)
            return true;
        if ((remainingPaidMask & policy.PaidEntropicBrewSlotMask) != 0 && !policy.HasSozu)
            return true;
        if (policy.PaidOptionalPotionCount == 0 || remainingPaidMask == 0)
            return false;
        if (policy.HasNonPotionHealOrUnknownGeneration || policy.HasPureGrowthTargets
            || key.ExplicitPotionCount > 0)
            return true;
        if (!key.Won || !key.Survives || key.DeathSaveUseCount > 0)
            return true;
        if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (key.OutstandingStolen > 0 || key.ForfeitsGold))
        {
            return true;
        }

        // Fast exact small-belt subset retirement: if the root static Paid ceiling (exact joint subset enumeration
        // for <= 6 paid slots) provably cannot beat this clean 0-potion victory, no paid optional subset can improve on it.
        if (key.HasCentiPrecision)
        {
            HotTrackUpperBound staticPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in policy);
            if (staticPaid.IsBounded
                && HotEconomicUpperBounds.CannotBeat(in staticPaid, in key, in policy, allowScoreTie: true))
            {
                return false;
            }
        }

        int hpScale = HotRouteQuality.PersistentHpScale(policy.StrategicBossHpRelief);

        // Price the cheapest remaining unused paid slot (falls back to root minimum if slot costs unavailable).
        int minRemainingRawCost = int.MaxValue;
        if (rootPotionCosts != null)
        {
            int slotLimit = Math.Min((int)policy.RootPotionSlotCount, rootPotionCosts.Length);
            for (int slot = 0; slot < slotLimit; slot++)
            {
                if ((remainingPaidMask & (1 << slot)) == 0)
                    continue;
                int slotCost = rootPotionCosts[slot];
                if (slotCost >= 0 && hasRootState && rules != null)
                {
                    HotPotionDef def = rules.Potions[rootState.Potions[slot]];
                    if (ResolvePotionId(def) == HotCustomPotionId.BloodPotion
                        && !policy.PotionThresholds.TryGetOverride(def.Entry, out _)
                        && policy.BrightestFlameEffectiveMaxHpLimit.HasValue)
                        slotCost = Math.Min(slotCost, 12);
                }
                if (slotCost >= 0 && slotCost < minRemainingRawCost)
                    minRemainingRawCost = slotCost;
            }
        }
        if (minRemainingRawCost == int.MaxValue)
            minRemainingRawCost = Math.Min(policy.MinPaidOptionalRawHpCost, 12);

        // An actual reward contributes inventory value once. Its full value is a safe
        // upper bound on the improvement available from a different ending belt.
        int minNetCostCenti = policy.EncounterBossHpRelief == BossHpRelief.RunEnding
            ? HotSearchConstants.RunEndingPotionTieBreakCenti
            : minRemainingRawCost * HotSearchConstants.HpFixedScale;

        bool hasRemainingHeal = (remainingPaidMask & policy.PaidHealPotionSlotMask) != 0;
        bool hasRemainingFruitJuice = (remainingPaidMask & policy.PaidFruitJuiceSlotMask) != 0;
        bool hasRemainingEntropic = (remainingPaidMask & policy.PaidEntropicBrewSlotMask) != 0;

        int endMaxHp = key.EndPlayerMaxHp > 0 ? key.EndPlayerMaxHp : policy.InitialPlayerMaxHp;
        int endPostHealHp = key.PlayerHp + HotRouteQuality.RankedPostCombatRelicHeal(
            policy.PostCombatRelicHeal,
            key.Won,
            key.PlayerHp,
            endMaxHp);

        int remainingFruitJuiceMaxHpGain = 0;
        int remainingHealCap = 0;
        bool hasUnboundedHeal = hasRemainingEntropic;
        if (hasRootState && rules != null && (hasRemainingHeal || hasRemainingFruitJuice))
        {
            int slotLimit = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);
            for (int slot = 0; slot < slotLimit; slot++)
            {
                if ((remainingPaidMask & (1 << slot)) == 0)
                    continue;
                ushort defId = rootState.Potions[slot];
                if (defId == 0 || defId >= rules.Potions.Length)
                    continue;
                HotPotionDef pDef = rules.Potions[defId];
                if (ResolvePotionId(pDef) == HotCustomPotionId.FruitJuice)
                    remainingFruitJuiceMaxHpGain += pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 5;
            }
        }

        if (!hasUnboundedHeal && hasRemainingHeal)
        {
            if (!hasRootState || rules == null || (rootState.ActiveHookMask & (ulong)HotHookMask.ModifyHealAmount) != 0)
            {
                hasUnboundedHeal = true;
            }
            else
            {
                int slotLimit = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);
                int maxHpUpperBound = policy.InitialPlayerMaxHp + remainingFruitJuiceMaxHpGain;
                int rootRegen = HotCombatEngine.GetPowerAmountById(in rootState, rules, ownerSlot: 0, HotPowerId.RegenPower);
                int addedRegenStacks = 0;

                for (int slot = 0; slot < slotLimit; slot++)
                {
                    ushort bit = (ushort)(1 << slot);
                    if ((remainingPaidMask & policy.PaidHealPotionSlotMask & bit) == 0)
                        continue;
                    ushort defId = rootState.Potions[slot];
                    if (defId == 0 || defId >= rules.Potions.Length)
                    {
                        hasUnboundedHeal = true;
                        break;
                    }
                    HotPotionDef pDef = rules.Potions[defId];
                    HotCustomPotionId pId = ResolvePotionId(pDef);
                    switch (pId)
                    {
                        case HotCustomPotionId.BloodPotion:
                        {
                            int pct = pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 20;
                            remainingHealCap += (int)((decimal)maxHpUpperBound * ((decimal)pct / 100m));
                            break;
                        }
                        case HotCustomPotionId.Ambergris:
                        {
                            int pct = pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 50;
                            remainingHealCap += (int)((decimal)maxHpUpperBound * ((decimal)pct / 100m));
                            break;
                        }
                        case HotCustomPotionId.RegenPotion:
                            addedRegenStacks += pDef.PrimaryValue > 0 ? pDef.PrimaryValue : 5;
                            break;
                        case HotCustomPotionId.FruitJuice:
                            // FruitJuice +MaxHp/+HP headroom is accounted for separately below (never double-counted).
                            break;
                        default:
                            hasUnboundedHeal = true;
                            break;
                    }
                    if (hasUnboundedHeal)
                        break;
                }

                if (!hasUnboundedHeal && addedRegenStacks > 0)
                {
                    int totalRegen = rootRegen + addedRegenStacks;
                    remainingHealCap += ((totalRegen * (totalRegen + 1)) / 2) - ((rootRegen * (rootRegen + 1)) / 2);
                }
            }
        }

        int maxRawHpGain;
        if (hasUnboundedHeal)
        {
            maxRawHpGain = Math.Max(0, policy.InitialPlayerMaxHp - endPostHealHp);
        }
        else
        {
            int bestUnhealedEndHp = Math.Min(
                policy.InitialPlayerMaxHp,
                policy.InitialPlayerHp + policy.PostCombatRelicHeal.UnconditionalHeal);
            if (policy.PostCombatRelicHeal.WoundedHeal > 0)
            {
                int woundedCapHp = Math.Min(
                    policy.InitialPlayerMaxHp,
                    ((policy.InitialPlayerMaxHp * policy.PostCombatRelicHeal.WoundedHpPercent) / 100)
                        + policy.PostCombatRelicHeal.WoundedHeal);
                if (woundedCapHp > bestUnhealedEndHp)
                    bestUnhealedEndHp = woundedCapHp;
            }
            int bestReachableEndHp = Math.Min(
                policy.InitialPlayerMaxHp,
                bestUnhealedEndHp + remainingHealCap);
            maxRawHpGain = Math.Max(0, bestReachableEndHp - endPostHealHp);
        }

        long maxPossibleGainCenti = (long)maxRawHpGain * hpScale
            + (key.EmptyPotionSlots == 0 ? policy.BaseReplacementCreditCenti : 0);

        int maxHpLoss = Math.Max(0, policy.InitialPlayerMaxHp - endMaxHp);
        if (maxHpLoss > 0 && policy.StrategicBossHpRelief != BossHpRelief.RunEnding)
            maxPossibleGainCenti += (long)maxHpLoss * HotSearchConstants.MaxHpLossWeightCenti;

        if (hasRemainingFruitJuice || hasRemainingEntropic)
        {
            int fjGainHp = remainingFruitJuiceMaxHpGain > 0 ? remainingFruitJuiceMaxHpGain
                : 5 * System.Numerics.BitOperations.PopCount((uint)(remainingPaidMask & policy.PaidFruitJuiceSlotMask));
            if (hasRemainingEntropic)
                fjGainHp = Math.Max(fjGainHp, 5 * Math.Max(1, (int)policy.RootPotionSlotCount));
            int maxHpGainBonus = (policy.StrategicBossHpRelief != BossHpRelief.RunEnding && !policy.IgnoreLongTermRewards)
                ? fjGainHp * HotSearchConstants.MaxHpGainWeightCenti
                : 0;
            maxPossibleGainCenti += (long)fjGainHp * hpScale + maxHpGainBonus;
        }

        if (policy.HasAnyStrategyTargets && !key.AllStrategyTargetsSatisfied)
        {
            if (policy.HasRelicTargets && !key.AllRelicTargetsSatisfied)
            {
                HotRelicTargetEntry[] targets = policy.RelicTargets;
                long unrealizedRelicHp = 0L;
                for (int i = 0; i < targets.Length; i++)
                {
                    HotRelicTargetEntry t = targets[i];
                    if ((key.RelicSatisfiedMask & (1U << (int)t.Id)) != 0)
                        continue;
                    if (t.Id == RelicCounterId.MeatOnTheBone)
                    {
                        unrealizedRelicHp += ActEndingBossPolicy.PersistentValueOfRecoveredHp(
                            policy.PostCombatRelicHeal.WoundedHeal,
                            policy.StrategicBossHpRelief);
                    }
                    else if (t.HpAllowance > 0)
                    {
                        unrealizedRelicHp += t.HpAllowance;
                    }
                }
                maxPossibleGainCenti += unrealizedRelicHp * HotSearchConstants.HpFixedScale;
            }
        }

        return maxPossibleGainCenti >= minNetCostCenti;
    }
}
