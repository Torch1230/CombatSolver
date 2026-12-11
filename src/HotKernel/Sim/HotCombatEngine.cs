using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotKernel;

internal enum HotActionKind : byte
{
    PlayCard = 0,
    UsePotion = 1,
    EndTurn = 2,
    TurnSetup = 3,
}

internal readonly record struct HotAction(
    HotActionKind Kind,
    byte SlotOrHandIdx,
    sbyte TargetEnemySlot)
{
    public static HotAction PlayCard(int handIdx, int targetEnemySlot = -1)
        => new(HotActionKind.PlayCard, (byte)handIdx, (sbyte)targetEnemySlot);

    public static HotAction UsePotion(int slot, int targetEnemySlot = -1)
        => new(HotActionKind.UsePotion, (byte)slot, (sbyte)targetEnemySlot);

    public static HotAction EndTurn()
        => new(HotActionKind.EndTurn, 0, -1);

    public static HotAction TurnSetup()
        => new(HotActionKind.TurnSetup, 0, -1);
}

internal readonly record struct HotStepResult(
    bool Executed,
    bool NeedsChoice,
    HotCombatOutcome Outcome);

/// <summary>
/// Zero-allocation contiguous-memory combat simulation kernel targeting STS2 0.113.1.
/// </summary>
internal static partial class HotCombatEngine
{
    [ThreadStatic]
    internal static bool t_omitMonsterLogOverflow;

    /// <summary>
    /// Eagerly materializes CLR per-thread <c>[ThreadStatic]</c> storage blocks across all HotKernel
    /// simulation classes on a worker thread's startup so first-touch initialization never allocates
    /// inside a measured search wave.
    /// </summary>
    internal static void WarmWorkerThreadStatics()
    {
        _ = GetPendingGeneratedChoiceOptions();
        ClearPendingChoiceUidFilters();
        HotPiles.PopActiveRules(HotPiles.PushActiveRules(null));
        HotFoolTarot.WarmThreadStatics();
        HotRegentNecro.ClearPendingEndTurnRequest();
    }

    public static ulong RecomputeActiveHookMask(in CombatHotState s, HotRules rules)
    {
        ulong mask = rules.StaticRelicHookMask;

        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.Amount != 0 && p.PowerDefId < rules.Powers.Length)
                mask |= (ulong)rules.Powers[p.PowerDefId].HookMask;
        }

        int totalCards = s.TotalCardCount;
        for (int i = 0; i < totalCards; i++)
        {
            ushort cardDefId = s.Cards[i].CardDefId;
            if (cardDefId < rules.Cards.Length)
                mask |= (ulong)rules.Cards[cardDefId].HookMask;
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasPendingTurnSetup(in CombatHotState s)
        => (s.CombatFlags & HotCombatFlags.PendingTurnSetup) != 0;

    public static bool CanPlayCard(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        int handIdx)
    {
        if (HasPendingTurnSetup(in s))
            return false;
        return CanPlayCardIgnoringSetup(in s, cold, rules, handIdx);
    }

    internal static bool CanPlayCardIgnoringSetup(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        int handIdx)
    {
        if (!IsInProgress(in s) || s.TerminalOutcome != HotCombatOutcome.Ongoing)
            return false;
        if (s.CurrentSide != HotCombatSide.Player)
            return false;
        if ((s.Player.Flags & HotCreatureFlags.Alive) == 0)
            return false;
        if ((uint)handIdx >= (uint)s.HandCount)
            return false;

        ref readonly HotCard card = ref s.Cards[handIdx];
        if ((card.LocalKeywordsMask & HotCardKeywordMask.Unplayable) != 0)
            return false;

        int energyCost = GetEffectiveEnergyCost(in s, in card, cold, rules, isInPlayablePile: true);
        int starCost = GetEffectiveStarCost(in s, in card, cold, rules, isInPlayablePile: true);
        if (energyCost > s.Energy || starCost > s.Stars)
            return false;

        HotCardDef def = rules.Cards[card.CardDefId];
        if (GetEffectiveCardTargetType(in s, in card, def, rules) == TargetType.AnyEnemy && !HasAnyLivingEnemy(in s))
            return false;

        if (!CheckShouldPlayRestrictions(in s, in card, def, rules))
            return false;

        if (!CheckCardIsPlayable(in s, def, rules))
            return false;

        return true;
    }

    public static bool CanPlayCard(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        int handIdx,
        int targetEnemySlot)
    {
        if (!CanPlayCard(in s, cold, rules, handIdx))
            return false;

        ref readonly HotCard card = ref s.Cards[handIdx];
        HotCardDef def = rules.Cards[card.CardDefId];
        if (GetEffectiveCardTargetType(in s, in card, def, rules) == TargetType.AnyEnemy)
            return IsValidEnemyTarget(in s, targetEnemySlot);

        return true;
    }

    /// <summary>
    /// Exact STS2 0.113.1 dynamic <c>CardModel.TargetType</c> resolution:
    /// <c>Shiv</c> becomes <see cref="TargetType.AllEnemies"/> with <c>FanOfKnivesPower</c>;
    /// <c>SovereignBlade</c> becomes <see cref="TargetType.AllEnemies"/> with <c>SeekingEdgePower</c>;
    /// <c>MadScience</c> uses <see cref="TargetType.AnyEnemy"/> when its TinkerTimeType is Attack, else <see cref="TargetType.Self"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TargetType GetEffectiveCardTargetType(
        in CombatHotState s,
        in HotCard card,
        HotCardDef def,
        HotRules rules)
    {
        switch (def.CardId)
        {
            case HotCustomCardId.Shiv:
                return GetPowerAmountById(in s, rules, 0, HotPowerId.FanOfKnivesPower) > 0
                    ? TargetType.AllEnemies
                    : TargetType.AnyEnemy;

            case HotCustomCardId.SovereignBlade:
                return GetPowerAmountById(in s, rules, 0, HotPowerId.SeekingEdgePower) > 0
                    ? TargetType.AllEnemies
                    : TargetType.AnyEnemy;

            case HotCustomCardId.MadScience:
            {
                CardType msType = (CardType)(card.CardPrivate & 0xFFFF);
                if (msType == CardType.None)
                    msType = def.Type;
                return msType == CardType.Attack ? TargetType.AnyEnemy : TargetType.Self;
            }

            default:
                return def.Target;
        }
    }

    public static bool CanUsePotion(in CombatHotState s, HotRules rules, int slot)
    {
        if (!IsInProgress(in s) || s.TerminalOutcome != HotCombatOutcome.Ongoing)
            return false;
        if (HasPendingTurnSetup(in s))
            return false;
        if (s.CurrentSide != HotCombatSide.Player)
            return false;
        if ((s.Player.Flags & HotCreatureFlags.Alive) == 0)
            return false;
        if ((uint)slot >= (uint)s.PotionSlotCount || (uint)slot >= HotLimits.MaxPotions)
            return false;

        ushort potionDefId = s.Potions[slot];
        if (potionDefId == 0 || potionDefId >= rules.Potions.Length)
            return false;

        HotPotionDef def = rules.Potions[potionDefId];
        if (!def.IsCombatUsable)
            return false;
        if (def.Target == TargetType.AnyEnemy && !HasAnyLivingEnemy(in s))
            return false;

        return true;
    }

    public static bool CanUsePotion(in CombatHotState s, HotRules rules, int slot, int targetEnemySlot)
    {
        if (!CanUsePotion(in s, rules, slot))
            return false;

        HotPotionDef def = rules.Potions[s.Potions[slot]];
        if (def.Target == TargetType.AnyEnemy)
            return IsValidEnemyTarget(in s, targetEnemySlot);

        return true;
    }

    public static int EnumerateLegalActions(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        Span<HotAction> dst,
        bool includePotions = false)
        => EnumerateLegalActionsCore(
            in s, cold, rules, dst, default, default, default, includePotions, writeCosts: false);

    public static int EnumerateLegalActions(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        Span<HotAction> dst,
        ReadOnlySpan<ushort> blockedCardPlayDefIds,
        bool includePotions = false)
        => EnumerateLegalActionsCore(
            in s, cold, rules, dst, default, default, blockedCardPlayDefIds, includePotions, writeCosts: false);

    internal static int EnumerateLegalActionsWithCosts(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        Span<HotAction> dst,
        Span<int> handEnergyCosts,
        Span<int> handStarCosts,
        ReadOnlySpan<ushort> blockedCardPlayDefIds,
        bool includePotions = false)
        => EnumerateLegalActionsCore(
            in s, cold, rules, dst, handEnergyCosts, handStarCosts, blockedCardPlayDefIds, includePotions, writeCosts: true);

    private static int EnumerateLegalActionsCore(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        Span<HotAction> dst,
        Span<int> handEnergyCosts,
        Span<int> handStarCosts,
        ReadOnlySpan<ushort> blockedCardPlayDefIds,
        bool includePotions,
        bool writeCosts)
    {
        if (!IsInProgress(in s) || s.TerminalOutcome != HotCombatOutcome.Ongoing || dst.IsEmpty)
            return 0;
        if (s.CurrentSide != HotCombatSide.Player || (s.Player.Flags & HotCreatureFlags.Alive) == 0)
            return 0;

        if (HasPendingTurnSetup(in s))
        {
            dst[0] = HotAction.TurnSetup();
            return 1;
        }

        int written = 0;
        int handCount = s.HandCount;
        int rosterCount = s.RosterCount;

        Span<byte> aliveEnemies = stackalloc byte[HotLimits.MaxEnemies];
        int aliveEnemyCount = 0;
        for (int r = 0; r < rosterCount; r++)
        {
            byte enemySlot = s.ActiveEnemyRoster[r];
            if ((s.Enemies[enemySlot].Vital.Flags & HotCreatureFlags.Alive) != 0)
                aliveEnemies[aliveEnemyCount++] = enemySlot;
        }

        if (handCount > 0)
        {
            int playStarts = s.Counters[(int)HotCounterSlot.CardPlayStartsThisTurn];
            bool allCardsBlocked = false;

            // Velvet Choker relic (default 6 cards per turn)
            if (rules.HasRelic(HotRelicId.VelvetChoker))
            {
                ushort vcDefId = rules.GetRelicDefId(HotRelicId.VelvetChoker);
                int limit = vcDefId != 0 && rules.Relics[vcDefId].PrimaryValue > 0
                    ? rules.Relics[vcDefId].PrimaryValue
                    : 6;
                if (playStarts >= limit)
                    allCardsBlocked = true;
            }

            bool hasEnthralledInHand = false;
            bool allHandAttacks = true;
            if (!allCardsBlocked)
            {
                for (int i = 0; i < handCount; i++)
                {
                    ushort hDefId = s.Cards[i].CardDefId;
                    if (hDefId >= rules.Cards.Length)
                    {
                        allHandAttacks = false;
                        continue;
                    }
                    HotCardDef hDef = rules.Cards[hDefId];
                    if (hDef.Type != CardType.Attack)
                        allHandAttacks = false;
                    if (hDef.CardId == HotCustomCardId.Enthralled)
                        hasEnthralledInHand = true;
                    else if (hDef.CardId == HotCustomCardId.Normality && playStarts >= 3)
                    {
                        allCardsBlocked = true;
                        break;
                    }
                }
            }

            bool modifyEnergyHook = (s.ActiveHookMask & (ulong)HotHookMask.ModifyEnergyCost) != 0;
            bool modifyStarHook = (s.ActiveHookMask & (ulong)(HotHookMask.ModifyStarCost | HotHookMask.ModifyEnergyCost)) != 0;
            bool blockSmog = false;
            bool blockBound = false;
            bool blockRinging = false;
            int borrowedTimeDelta = 0;
            int tangledDelta = 0;
            bool hasCurious = false;
            bool freeAllEnergy = false;
            bool freeAllStars = false;
            bool freeAttack = false;
            bool freeSkill = false;
            bool freePower = false;
            bool hasVeilpiercer = false;
            bool hasFanOfKnives = false;
            bool hasSeekingEdge = false;

            if (!allCardsBlocked)
            {
                int powerCount = s.PowerCount;
                for (int i = 0; i < powerCount; i++)
                {
                    ref readonly HotPower p = ref s.Powers[i];
                    if (p.Amount <= 0 || p.PowerDefId >= rules.Powers.Length)
                        continue;

                    HotPowerId powerId = rules.Powers[p.PowerDefId].PowerId;
                    if (p.OwnerSlot != 0)
                    {
                        if (modifyEnergyHook && powerId == HotPowerId.EnsemblePower)
                            freeAllEnergy = true;
                        continue;
                    }

                    switch (powerId)
                    {
                        case HotPowerId.SlothPower:
                            if (p.Aux0 >= p.Amount)
                            {
                                allCardsBlocked = true;
                                goto DonePowerScan;
                            }
                            break;

                        case HotPowerId.EncorePower:
                            if (p.Aux0 + p.Aux1 >= p.Amount)
                            {
                                allCardsBlocked = true;
                                goto DonePowerScan;
                            }
                            break;

                        case HotPowerId.SmoggyPower:
                            blockSmog = true;
                            break;

                        case HotPowerId.ChainsOfBindingPower:
                            if (p.Aux0 != 0)
                                blockBound = true;
                            break;

                        case HotPowerId.RingingPower:
                            if (playStarts > 0)
                                blockRinging = true;
                            break;

                        case HotPowerId.FanOfKnivesPower:
                            hasFanOfKnives = true;
                            break;

                        case HotPowerId.SeekingEdgePower:
                            hasSeekingEdge = true;
                            break;

                        case HotPowerId.BorrowedTimePower:
                            if (modifyEnergyHook)
                                borrowedTimeDelta += p.Amount;
                            break;

                        case HotPowerId.TangledPower:
                            if (modifyEnergyHook)
                                tangledDelta += p.Amount;
                            break;

                        case HotPowerId.CuriousPower:
                            if (modifyEnergyHook)
                                hasCurious = true;
                            break;

                        case HotPowerId.CorruptionPower:
                            if (modifyEnergyHook)
                                freeSkill = true;
                            break;

                        case HotPowerId.FreeAttackPower:
                            if (modifyEnergyHook)
                                freeAttack = true;
                            break;

                        case HotPowerId.FreeSkillPower:
                            if (modifyEnergyHook)
                                freeSkill = true;
                            break;

                        case HotPowerId.FreePowerPower:
                            if (modifyEnergyHook)
                                freePower = true;
                            break;

                        case HotPowerId.VeilpiercerPower:
                            if (modifyEnergyHook)
                                hasVeilpiercer = true;
                            break;

                        case HotPowerId.VoidFormPower:
                            if (p.Aux0 < p.Amount)
                            {
                                if (modifyEnergyHook)
                                    freeAllEnergy = true;
                                if (modifyStarHook)
                                    freeAllStars = true;
                            }
                            break;
                    }
                }
            }
        DonePowerScan:

            if (!allCardsBlocked)
            {
                bool brilliantScarfReady = (modifyEnergyHook || modifyStarHook) && IsBrilliantScarfFreePlayReady(in s, rules);
                bool brilliantScarfEnergy = modifyEnergyHook && brilliantScarfReady;
                bool brilliantScarfStar = modifyStarHook && brilliantScarfReady;
                bool hasSpikedGauntlets = rules.HasRelic(HotRelicId.SpikedGauntlets);
                bool anyAfflCheck = tangledDelta != 0 || blockSmog || blockBound || blockRinging;
                bool hasAliveOsty = (s.CombatFlags & HotCombatFlags.HasOsty) != 0
                    && (s.Osty.Flags & HotCreatureFlags.Alive) != 0;
                int playerEnergy = s.Energy;
                int playerStars = s.Stars;

                for (int handIdx = 0; handIdx < handCount; handIdx++)
                {
                    ref readonly HotCard handCard = ref s.Cards[handIdx];
                    if ((handCard.LocalKeywordsMask & HotCardKeywordMask.Unplayable) != 0)
                        continue;
                    if (!blockedCardPlayDefIds.IsEmpty
                        && blockedCardPlayDefIds.IndexOf(handCard.CardDefId) >= 0)
                    {
                        continue;
                    }

                    HotCardDef def = rules.Cards[handCard.CardDefId];
                    if (hasEnthralledInHand && def.CardId != HotCustomCardId.Enthralled)
                        continue;

                    HotAfflictionId cardAffl = HotAfflictionId.None;
                    if (anyAfflCheck && handCard.AfflId != 0 && handCard.AfflId < rules.Afflictions.Length)
                    {
                        cardAffl = rules.Afflictions[handCard.AfflId].AfflictionId;
                        if ((blockSmog && cardAffl == HotAfflictionId.Smog)
                            || (blockBound && cardAffl == HotAfflictionId.Bound)
                            || (blockRinging && cardAffl == HotAfflictionId.Ringing))
                        {
                            continue;
                        }
                    }

                    int energyCost;
                    if ((handCard.Flags & HotCardFlags.CostsX) != 0)
                    {
                        energyCost = playerEnergy;
                    }
                    else if (handCard.BaseEnergyCost < 0)
                    {
                        energyCost = handCard.BaseEnergyCost;
                    }
                    else if (hasCurious && def.Type == CardType.Power)
                    {
                        energyCost = GetEffectiveEnergyCost(in s, in handCard, cold, rules, isInPlayablePile: true);
                    }
                    else
                    {
                        int cost = Math.Max(0, HotCostModifiers.GetLocalEnergyCost(in handCard, cold));
                        if (def.CardId == HotCustomCardId.Coda)
                        {
                            int melodies = CountStartedMelodies(in s);
                            if (melodies > 0)
                                cost = Math.Max(0, cost - 2 * melodies);
                        }
                        else if (def.CardId == HotCustomCardId.ChoLimbs)
                        {
                            if (s.Fool.MelodyStarted[0] > 0 || s.Fool.MelodyStarted[2] > 0)
                                cost = Math.Max(0, cost - 2);
                        }

                        if (def.Type == CardType.Power && hasSpikedGauntlets)
                            cost += 1;

                        if (modifyEnergyHook)
                        {
                            if (freeAllEnergy
                                || (freeAttack && def.Type == CardType.Attack)
                                || (freeSkill && def.Type == CardType.Skill)
                                || (freePower && def.Type == CardType.Power)
                                || (hasVeilpiercer && IsCardEthereal(in s, in handCard, rules)))
                            {
                                cost = 0;
                            }
                            else
                            {
                                cost += borrowedTimeDelta;
                                if (tangledDelta != 0 && cardAffl == HotAfflictionId.Entangled)
                                    cost += tangledDelta;
                                if (cost > 0 && brilliantScarfEnergy)
                                    cost = 0;
                            }
                        }

                        energyCost = Math.Max(0, cost);
                    }

                    if (energyCost > playerEnergy)
                        continue;

                    int starCost;
                    if ((handCard.Flags & HotCardFlags.HasStarCostX) != 0)
                    {
                        starCost = playerStars;
                    }
                    else
                    {
                        int sc = Math.Max(0, HotCostModifiers.GetEffectiveStarCost(in handCard, cold));
                        if (sc > 0 && (freeAllStars || brilliantScarfStar))
                            sc = 0;
                        starCost = sc;
                    }

                    if (starCost > playerStars)
                        continue;

                    if (def.CardId == HotCustomCardId.Clash && !allHandAttacks)
                        continue;
                    if (def.CardId == HotCustomCardId.GrandFinale && s.DrawCount != 0)
                        continue;
                    if (def.CardId == HotCustomCardId.HighFive && !hasAliveOsty)
                        continue;

                    TargetType effTarget;
                    switch (def.CardId)
                    {
                        case HotCustomCardId.Shiv:
                            effTarget = hasFanOfKnives ? TargetType.AllEnemies : TargetType.AnyEnemy;
                            break;
                        case HotCustomCardId.SovereignBlade:
                            effTarget = hasSeekingEdge ? TargetType.AllEnemies : TargetType.AnyEnemy;
                            break;
                        case HotCustomCardId.MadScience:
                        {
                            CardType msType = (CardType)(handCard.CardPrivate & 0xFFFF);
                            if (msType == CardType.None)
                                msType = def.Type;
                            effTarget = msType == CardType.Attack ? TargetType.AnyEnemy : TargetType.Self;
                            break;
                        }
                        default:
                            effTarget = def.Target;
                            break;
                    }

                    if (effTarget == TargetType.AnyEnemy)
                    {
                        if (aliveEnemyCount == 0)
                            continue;
                        if (writeCosts && (uint)handIdx < (uint)handEnergyCosts.Length)
                        {
                            handEnergyCosts[handIdx] = Math.Max(0, energyCost);
                            handStarCosts[handIdx] = Math.Max(0, starCost);
                        }
                        for (int a = 0; a < aliveEnemyCount; a++)
                        {
                            if (written >= dst.Length)
                                return written;
                            dst[written++] = HotAction.PlayCard(handIdx, aliveEnemies[a]);
                        }
                    }
                    else
                    {
                        if (writeCosts && (uint)handIdx < (uint)handEnergyCosts.Length)
                        {
                            handEnergyCosts[handIdx] = Math.Max(0, energyCost);
                            handStarCosts[handIdx] = Math.Max(0, starCost);
                        }
                        if (written >= dst.Length)
                            return written;
                        dst[written++] = HotAction.PlayCard(handIdx, -1);
                    }
                }
            }
        }

        if (includePotions)
        {
            int potionSlots = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
            for (int slot = 0; slot < potionSlots; slot++)
            {
                ushort potionDefId = s.Potions[slot];
                if (potionDefId == 0 || potionDefId >= rules.Potions.Length)
                    continue;
                HotPotionDef pDef = rules.Potions[potionDefId];
                if (!pDef.IsCombatUsable)
                    continue;

                if (pDef.Target == TargetType.AnyEnemy)
                {
                    if (aliveEnemyCount == 0)
                        continue;
                    for (int a = 0; a < aliveEnemyCount; a++)
                    {
                        if (written >= dst.Length)
                            return written;
                        dst[written++] = HotAction.UsePotion(slot, aliveEnemies[a]);
                    }
                }
                else
                {
                    if (written >= dst.Length)
                        return written;
                    dst[written++] = HotAction.UsePotion(slot, -1);
                }
            }
        }

        if (written < dst.Length)
            dst[written++] = HotAction.EndTurn();

        return written;
    }

    public static HotStepResult Step(
        ref CombatHotState s,
        ref HotColdSidecar? cold,
        HotRules rules,
        HotExecScratch scratch,
        HotAction action,
        ReadOnlySpan<HotChoiceSelection> choices = default)
    {
        if (!IsInProgress(in s) || s.TerminalOutcome != HotCombatOutcome.Ongoing)
            return new HotStepResult(Executed: false, NeedsChoice: false, Outcome: s.TerminalOutcome);

        scratch.BeginAction(choices);
        ClearPendingChoiceUidFilters();
        t_requestEndPlayerTurn = false;

        HotRules? prevRules = HotPiles.PushActiveRules(rules);
        bool prevOmitMonsterLog = t_omitMonsterLogOverflow;
        t_omitMonsterLogOverflow = scratch.OmitMonsterLogOverflow;
        try
        {
            bool executed;
            switch (action.Kind)
            {
                case HotActionKind.PlayCard:
                    executed = ExecutePlayCard(ref s, ref cold, rules, scratch, action.SlotOrHandIdx, action.TargetEnemySlot);
                    break;

                case HotActionKind.UsePotion:
                {
                    if (!CanUsePotion(in s, rules, action.SlotOrHandIdx, action.TargetEnemySlot))
                    {
                        executed = false;
                    }
                    else
                    {
                        HotStepResult potionResult = HotPotions.UsePotion(
                            ref s,
                            ref cold,
                            rules,
                            scratch,
                            action.SlotOrHandIdx,
                            action.TargetEnemySlot);
                        executed = potionResult.Executed;
                    }
                    break;
                }

                case HotActionKind.EndTurn:
                    executed = ExecuteEndTurn(ref s, ref cold, rules, scratch);
                    break;

                case HotActionKind.TurnSetup:
                    executed = ExecuteTurnSetup(ref s, ref cold, rules, scratch);
                    break;

                default:
                    executed = false;
                    break;
            }

            if (executed && !scratch.NeedsChoice)
                CheckWinCondition(ref s, rules);

            return new HotStepResult(executed, scratch.NeedsChoice, s.TerminalOutcome);
        }
        finally
        {
            t_omitMonsterLogOverflow = prevOmitMonsterLog;
            HotPiles.PopActiveRules(prevRules);
        }
    }

    /// <summary>
    /// Computes post-combat victory healing from relics such as Burning Blood, Black Blood, and
    /// Meat on the Bone (STS2 triggers post-combat relic healing after combat teardown, so in-combat
    /// <c>Player.CurrentHp</c> stays exact for lockstep <c>ContinuationStamp</c> parity while search
    /// evaluation accounts for post-combat recovery).
    /// </summary>
    public static int ComputePostCombatRelicHeal(in CombatHotState s, HotRules rules)
    {
        if (s.TerminalOutcome != HotCombatOutcome.Victory || (s.Player.Flags & HotCreatureFlags.Alive) == 0)
            return 0;

        int missingHp = Math.Max(0, s.Player.MaxHp - s.Player.CurrentHp);
        if (missingHp == 0)
            return 0;

        int heal = rules.PostCombatRelicUnconditionalHeal;
        if (heal == 0 && rules.HasBurningBlood && rules.BurningBloodRelicDefId != 0)
        {
            short bbHeal = rules.Relics[rules.BurningBloodRelicDefId].PrimaryValue;
            heal += bbHeal > 0 ? bbHeal : 6;
        }

        if (rules.PostCombatRelicWoundedHeal > 0
            && rules.PostCombatRelicWoundedHpPercent > 0
            && s.Player.MaxHp > 0
            && s.Player.CurrentHp * 100 <= s.Player.MaxHp * rules.PostCombatRelicWoundedHpPercent)
        {
            heal += rules.PostCombatRelicWoundedHeal;
        }

        return Math.Min(missingHp, Math.Max(0, heal));
    }

    /// <summary>
    /// Zero-allocation read-only calculation of <c>CardModel.GetEnergyCostWithModifiers</c>
    /// (local cost modifiers + early pass + late pass matching STS2 0.113.1).
    /// </summary>
    internal static int GetEffectiveEnergyCost(
        in CombatHotState s,
        in HotCard card,
        HotColdSidecar? cold,
        HotRules rules,
        bool isInPlayablePile = true)
    {
        if ((card.Flags & HotCardFlags.CostsX) != 0)
            return s.Energy;
        if (card.BaseEnergyCost < 0)
            return card.BaseEnergyCost;

        int cost = Math.Max(0, HotCostModifiers.GetLocalEnergyCost(in card, cold));
        HotCardDef def = rules.Cards[card.CardDefId];

        // 1. Early card-self modifiers
        if (def.CardId == HotCustomCardId.Coda)
        {
            int melodies = CountStartedMelodies(in s);
            if (melodies > 0)
                cost = Math.Max(0, cost - 2 * melodies);
        }
        else if (def.CardId == HotCustomCardId.ChoLimbs)
        {
            if (s.Fool.MelodyStarted[0] > 0 || s.Fool.MelodyStarted[2] > 0)
                cost = Math.Max(0, cost - 2);
        }

        // 2. Early relic modifiers
        if (def.Type == CardType.Power && rules.HasRelic(HotRelicId.SpikedGauntlets))
            cost += 1;

        if ((s.ActiveHookMask & (ulong)HotHookMask.ModifyEnergyCost) == 0)
            return Math.Max(0, cost);

        HotAfflictionId cardAffl = card.AfflId != 0 && card.AfflId < rules.Afflictions.Length
            ? rules.Afflictions[card.AfflId].AfflictionId
            : HotAfflictionId.None;

        // 3+4. Combined single-pass power scan: every late-pass rule unconditionally sets cost to 0,
        // so returning 0 immediately on any late-pass hit is 100% identical to running early then late passes.
        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.Amount <= 0 || p.PowerDefId >= rules.Powers.Length)
                continue;

            HotPowerId powerId = rules.Powers[p.PowerDefId].PowerId;
            if (p.OwnerSlot != 0)
            {
                // STS2 0.114.0 EnsemblePower.cs:15-24,34-54: TryModifyEnergyCostInCombatLate sets cost to 0
                // whenever card.Owner.Creature != base.Owner and card is in Hand or Play.
                if (powerId == HotPowerId.EnsemblePower && isInPlayablePile)
                    return 0;
                continue;
            }

            switch (powerId)
            {
                case HotPowerId.BorrowedTimePower:
                    cost += p.Amount;
                    break;

                case HotPowerId.TangledPower:
                    if (cardAffl == HotAfflictionId.Entangled)
                        cost += p.Amount;
                    break;

                case HotPowerId.CuriousPower:
                    if (def.Type == CardType.Power && cost > 0)
                        cost = Math.Max(0, cost - p.Amount);
                    break;

                case HotPowerId.CorruptionPower:
                    if (def.Type == CardType.Skill)
                        return 0;
                    break;

                case HotPowerId.FreeAttackPower:
                    if (isInPlayablePile && def.Type == CardType.Attack)
                        return 0;
                    break;

                case HotPowerId.FreeSkillPower:
                    if (isInPlayablePile && def.Type == CardType.Skill)
                        return 0;
                    break;

                case HotPowerId.FreePowerPower:
                    if (isInPlayablePile && def.Type == CardType.Power)
                        return 0;
                    break;

                case HotPowerId.VeilpiercerPower:
                    if (isInPlayablePile && IsCardEthereal(in s, in card, rules))
                        return 0;
                    break;

                case HotPowerId.VoidFormPower:
                    if (isInPlayablePile && p.Aux0 < p.Amount)
                        return 0;
                    break;
            }
        }

        if (isInPlayablePile && cost > 0 && IsBrilliantScarfFreePlayReady(in s, rules))
            cost = 0;

        return Math.Max(0, cost);
    }

    /// <summary>
    /// Zero-allocation read-only calculation of <c>CardModel.GetStarCostWithModifiers</c>
    /// matching STS2 0.113.1 (<c>VoidFormPower</c>, <c>BrilliantScarf</c>).
    /// </summary>
    internal static int GetEffectiveStarCost(
        in CombatHotState s,
        in HotCard card,
        HotColdSidecar? cold,
        HotRules rules,
        bool isInPlayablePile = true)
    {
        if ((card.Flags & HotCardFlags.HasStarCostX) != 0)
            return s.Stars;

        int cost = Math.Max(0, HotCostModifiers.GetEffectiveStarCost(in card, cold));
        if (cost <= 0 || !isInPlayablePile)
            return Math.Max(0, cost);

        if ((s.ActiveHookMask & (ulong)(HotHookMask.ModifyStarCost | HotHookMask.ModifyEnergyCost)) != 0)
        {
            int powerCount = s.PowerCount;
            for (int i = 0; i < powerCount; i++)
            {
                ref readonly HotPower p = ref s.Powers[i];
                if (p.OwnerSlot == 0
                    && p.Amount > 0
                    && p.PowerDefId < rules.Powers.Length
                    && rules.Powers[p.PowerDefId].PowerId == HotPowerId.VoidFormPower
                    && p.Aux0 < p.Amount)
                {
                    return 0;
                }
            }

            if (IsBrilliantScarfFreePlayReady(in s, rules))
                return 0;
        }

        return cost;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBrilliantScarfFreePlayReady(in CombatHotState s, HotRules rules)
    {
        if (!rules.HasRelic(HotRelicId.BrilliantScarf))
            return false;
        byte slot = rules.GetRelicStateSlot(HotRelicId.BrilliantScarf);
        if (slot == 0xFF || slot >= HotLimits.MaxRelicStates)
            return false;
        ushort defId = rules.GetRelicDefId(HotRelicId.BrilliantScarf);
        int threshold = defId != 0 && rules.Relics[defId].PrimaryValue > 0
            ? rules.Relics[defId].PrimaryValue
            : 5;
        return s.RelicStates[slot].Current == threshold - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountStartedMelodies(in CombatHotState s)
    {
        int count = 0;
        if (s.Fool.MelodyStarted[0] > 0) count++;
        if (s.Fool.MelodyStarted[1] > 0) count++;
        if (s.Fool.MelodyStarted[2] > 0) count++;
        return count;
    }

    private static bool CheckShouldPlayRestrictions(
        in CombatHotState s,
        in HotCard card,
        HotCardDef def,
        HotRules rules,
        bool isAutoPlay = false)
    {
        int playStarts = s.Counters[(int)HotCounterSlot.CardPlayStartsThisTurn];

        // Velvet Choker relic (default 6 cards per turn)
        if (rules.HasRelic(HotRelicId.VelvetChoker))
        {
            ushort vcDefId = rules.GetRelicDefId(HotRelicId.VelvetChoker);
            int limit = vcDefId != 0 && rules.Relics[vcDefId].PrimaryValue > 0
                ? rules.Relics[vcDefId].PrimaryValue
                : 6;
            if (playStarts >= limit)
                return false;
        }

        // In-hand restriction curses (Enthralled, Normality)
        // STS2 0.113.1 Enthralled.cs:36-39: autoPlayType != AutoPlayType.None bypasses Enthralled.
        int handCount = s.HandCount;
        for (int i = 0; i < handCount; i++)
        {
            ushort handCardDefId = s.Cards[i].CardDefId;
            if (handCardDefId >= rules.Cards.Length)
                continue;
            HotCustomCardId handCardId = rules.Cards[handCardDefId].CardId;
            if (!isAutoPlay && handCardId == HotCustomCardId.Enthralled && def.CardId != HotCustomCardId.Enthralled)
                return false;
            if (handCardId == HotCustomCardId.Normality && playStarts >= 3)
                return false;
        }

        // Player power restrictions (Smoggy, ChainsOfBinding, Ringing, Sloth, Encore)
        HotAfflictionId cardAffl = card.AfflId != 0 && card.AfflId < rules.Afflictions.Length
            ? rules.Afflictions[card.AfflId].AfflictionId
            : HotAfflictionId.None;

        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.OwnerSlot != 0 || p.Amount <= 0 || p.PowerDefId >= rules.Powers.Length)
                continue;

            switch (rules.Powers[p.PowerDefId].PowerId)
            {
                case HotPowerId.SmoggyPower:
                    if (cardAffl == HotAfflictionId.Smog)
                        return false;
                    break;

                case HotPowerId.ChainsOfBindingPower:
                    if (cardAffl == HotAfflictionId.Bound && p.Aux0 != 0)
                        return false;
                    break;

                case HotPowerId.RingingPower:
                    if (cardAffl == HotAfflictionId.Ringing && playStarts > 0)
                        return false;
                    break;

                case HotPowerId.SlothPower:
                    if (p.Aux0 >= p.Amount)
                        return false;
                    break;

                case HotPowerId.EncorePower:
                    if (p.Aux0 + p.Aux1 >= p.Amount)
                        return false;
                    break;
            }
        }

        return true;
    }

    private static bool CheckCardIsPlayable(in CombatHotState s, HotCardDef def, HotRules rules)
    {
        switch (def.CardId)
        {
            case HotCustomCardId.Clash:
            {
                int handCount = s.HandCount;
                for (int i = 0; i < handCount; i++)
                {
                    if (rules.Cards[s.Cards[i].CardDefId].Type != CardType.Attack)
                        return false;
                }
                return true;
            }

            case HotCustomCardId.GrandFinale:
                return s.DrawCount == 0;

            case HotCustomCardId.HighFive:
                return (s.CombatFlags & HotCombatFlags.HasOsty) != 0
                    && (s.Osty.Flags & HotCreatureFlags.Alive) != 0;

            default:
                return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetPayableEnergyCost(in CombatHotState s, in HotCard card, HotColdSidecar? cold)
    {
        if ((card.Flags & HotCardFlags.CostsX) != 0)
            return s.Energy;
        return Math.Max(0, HotCostModifiers.GetLocalEnergyCost(in card, cold));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetPayableStarCost(in CombatHotState s, in HotCard card, HotColdSidecar? cold)
    {
        if ((card.Flags & HotCardFlags.HasStarCostX) != 0)
            return s.Stars;
        return Math.Max(0, HotCostModifiers.GetEffectiveStarCost(in card, cold));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddEnergyModPreservingInline(
        ref HotCard card,
        ref HotColdSidecar? cold,
        short amount,
        bool isAbsolute,
        int expiration,
        bool isReduceOnly)
    {
        if (!isAbsolute && amount == 0)
            return;
        if (isAbsolute && amount == 0 && card.BaseEnergyCost < 0 && (card.Flags & HotCardFlags.CostsX) == 0)
            return;

        HotCostModifiers.AddEnergyModifierExact(ref card, ref cold, amount, isAbsolute, expiration, isReduceOnly);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostAddThisTurn(ref HotCard card, ref HotColdSidecar? cold, int delta, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)delta, isAbsolute: false, expiration: (int)LocalCostModifierExpiration.EndOfTurn, isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostAddThisCombat(ref HotCard card, ref HotColdSidecar? cold, int delta, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)delta, isAbsolute: false, expiration: (int)LocalCostModifierExpiration.EndOfCombat, isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostAddUntilPlayed(ref HotCard card, ref HotColdSidecar? cold, int delta, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)delta, isAbsolute: false, expiration: (int)LocalCostModifierExpiration.WhenPlayed, isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostSetThisTurn(ref HotCard card, ref HotColdSidecar? cold, int cost, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)cost, isAbsolute: true, expiration: (int)LocalCostModifierExpiration.EndOfTurn, isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostSetThisCombat(ref HotCard card, ref HotColdSidecar? cold, int cost, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)cost, isAbsolute: true, expiration: (int)LocalCostModifierExpiration.EndOfCombat, isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CostSetThisTurnOrUntilPlayed(ref HotCard card, ref HotColdSidecar? cold, int cost, bool reduceOnly = false)
        => AddEnergyModPreservingInline(ref card, ref cold, (short)cost, isAbsolute: true, expiration: (int)(LocalCostModifierExpiration.EndOfTurn | LocalCostModifierExpiration.WhenPlayed), isReduceOnly: reduceOnly);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SetCardToFreeThisTurn(ref HotCard card, ref HotColdSidecar? cold)
    {
        CostSetThisTurnOrUntilPlayed(ref card, ref cold, 0);
        HotCostModifiers.AddTempStarCost(ref card, ref cold, 0, clearsWhenTurnEnds: true, clearsWhenCardIsPlayed: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsInProgress(in CombatHotState s)
        => (s.CombatFlags & HotCombatFlags.IsInProgress) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCombatEnding(in CombatHotState s)
        => IsInProgress(in s)
            && ((s.CombatFlags & HotCombatFlags.IsAboutToLose) != 0
                || (s.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) != 0
                || s.TerminalOutcome != HotCombatOutcome.Ongoing
                || (!HasAnyLivingEnemy(in s) && !HasAnyRevivingEnemy(in s)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCombatEnding(in CombatHotState s, HotRules rules)
        => IsInProgress(in s)
            && ((s.CombatFlags & HotCombatFlags.IsAboutToLose) != 0
                || (s.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) != 0
                || s.TerminalOutcome != HotCombatOutcome.Ongoing
                || !HasAnyLivingOrRevivingPrimaryEnemy(in s, rules));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsOverOrEnding(in CombatHotState s)
        => !IsInProgress(in s) || IsCombatEnding(in s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasAnyLivingEnemy(in CombatHotState s)
    {
        int rosterCount = s.RosterCount;
        for (int i = 0; i < rosterCount; i++)
        {
            byte enemySlot = s.ActiveEnemyRoster[i];
            if ((s.Enemies[enemySlot].Vital.Flags & HotCreatureFlags.Alive) != 0)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasAnyRevivingEnemy(in CombatHotState s)
    {
        int rosterCount = s.RosterCount;
        for (int i = 0; i < rosterCount; i++)
        {
            byte enemySlot = s.ActiveEnemyRoster[i];
            if (s.Enemies[enemySlot].DeathPhase is HotDeathPhase.Reviving or HotDeathPhase.PendingDeathContinuation)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasAnyLivingOrRevivingPrimaryEnemy(in CombatHotState s, HotRules rules)
    {
        ushort minionDefId = rules.GetPowerDefId(HotPowerId.MinionPower);
        int rosterCount = s.RosterCount;
        for (int i = 0; i < rosterCount; i++)
        {
            byte enemySlot = s.ActiveEnemyRoster[i];
            bool aliveOrReviving = (s.Enemies[enemySlot].Vital.Flags & HotCreatureFlags.Alive) != 0
                || s.Enemies[enemySlot].DeathPhase is HotDeathPhase.Reviving or HotDeathPhase.PendingDeathContinuation;
            if (!aliveOrReviving)
                continue;
            if (minionDefId == 0 || GetPowerAmount(in s, (byte)(3 + enemySlot), minionDefId) <= 0)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsValidEnemyTarget(in CombatHotState s, int enemySlot)
    {
        if ((uint)enemySlot >= (uint)s.EnemyCount)
            return false;
        const HotCreatureFlags required = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster;
        return (s.Enemies[enemySlot].Vital.Flags & required) == required;
    }

    internal static bool CheckWinCondition(ref CombatHotState s, HotRules rules)
    {
        if (!IsInProgress(in s))
            return s.TerminalOutcome != HotCombatOutcome.Ongoing;

        if ((s.CombatFlags & HotCombatFlags.IsAboutToLose) != 0 || (s.Player.Flags & HotCreatureFlags.Alive) == 0)
        {
            s.TerminalOutcome = HotCombatOutcome.Defeat;
            s.TerminalTurn = (byte)Math.Clamp(s.PlayerTurnNumber, 0, byte.MaxValue);
            s.CombatFlags &= ~(HotCombatFlags.IsAboutToLose | HotCombatFlags.IsInProgress);
            return true;
        }

        if ((s.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) != 0)
        {
            s.TerminalOutcome = HotCombatOutcome.EventDefeat;
            s.TerminalTurn = (byte)Math.Clamp(s.PlayerTurnNumber, 0, byte.MaxValue);
            s.CombatFlags &= ~HotCombatFlags.IsInProgress;
            return true;
        }

        if (s.TerminalOutcome == HotCombatOutcome.Victory || !HasAnyLivingOrRevivingPrimaryEnemy(in s, rules))
        {
            s.TerminalOutcome = HotCombatOutcome.Victory;
            s.TerminalTurn = (byte)Math.Clamp(s.PlayerTurnNumber, 0, byte.MaxValue);
            s.CombatFlags &= ~HotCombatFlags.IsInProgress;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCreatureSlotValid(in CombatHotState s, byte slot)
    {
        if (slot == 0)
            return true;
        if (slot == 1)
            return (s.CombatFlags & HotCombatFlags.HasOsty) != 0;
        if (slot == 2)
            return (s.CombatFlags & HotCombatFlags.HasWuppy) != 0;
        int enemySlot = slot - 3;
        return enemySlot >= 0 && enemySlot < s.EnemyCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref HotCreature GetCreatureRef(ref CombatHotState s, byte slot)
    {
        if (slot == 0)
            return ref s.Player;
        if (slot == 1)
            return ref s.Osty;
        if (slot == 2)
            return ref s.Wuppy;
        return ref s.Enemies[slot - 3].Vital;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasActiveRelic(HotRules rules, string entry)
    {
        ushort defId = rules.FindRelicDefId(entry);
        if (defId == 0)
            return false;
        ushort[] active = rules.ActiveRelicDefIds;
        for (int i = 0; i < active.Length; i++)
        {
            if (active[i] == defId)
                return true;
        }
        return false;
    }
}
