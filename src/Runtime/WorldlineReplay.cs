using System.Runtime.InteropServices;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// A fork copies the current cursor and its resource ledger, keeping the anchor's rules and policy.
internal sealed class WorldlineReplay
{
    private CombatHotState _state;
    private HotColdSidecar? _cold;
    private readonly HotRules _rules;
    private readonly HotSearchPolicy _policy;
    private readonly short[] _rootCosts;
    private readonly int _minimumExplicitPotionUses;
    private readonly HotExecScratch _scratch = new();
    private ushort _usedRootBottles;
    private ushort _explicitRootBottles;
    private int _forcedUses;
    private int _explicitUses;
    private int _potionUses;
    private int _paidCount;
    private int _paidCost;
    private bool _brightestFlameAllowed = true;
    public HotChoiceSelection[] LastSelections { get; private set; } = [];

    public WorldlineReplay(WorldlineSearchInput input)
    {
        var (root, damage, policy, _, _, hasPriorExplicitPotion) = input;
        _state = root.HotRoot.RootState;
        _cold = root.HotRoot.RootCold;
        _rules = root.HotRoot.Rules;
        _rootCosts = HotPotionPolicy.BuildRootSlotCosts(root, in _state, _rules, policy.PotionStrategy.Thresholds);
        _policy = new HotSearchPolicy(root, damage, policy, _rules, in _state, _rootCosts);
        _minimumExplicitPotionUses = Math.Max(_policy.MinimumRequiredPotionUses,
            policy.PotionPolicy == SolverPotionPolicy.RequireAtLeastOne && !hasPriorExplicitPotion ? 1 : 0);
    }

    public WorldlineReplay Fork() => (WorldlineReplay)MemberwiseClone();

    public bool IsVictory => _state.TerminalOutcome == HotCombatOutcome.Victory;
    public int PlayerHp => _state.Player.CurrentHp;
    public int PlayerMaxHp => _state.Player.MaxHp;
    public int Turn => _state.PlayerTurnNumber;
    public bool PreservesResources => _policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
    public bool AllowsAnchor(in HotRouteKey key)
        => !key.Won || HotPotionPolicy.SatisfiesHardConstraints(in key, in _policy)
            && key.ExplicitPotionCount >= _minimumExplicitPotionUses;
    public int AnchorRelicHeal(in HotRouteKey key)
        => HotRouteQuality.RankedPostCombatRelicHeal(_policy.PostCombatRelicHeal,
            key.Won, key.PlayerHp, key.EndPlayerMaxHp);

    public bool Matches(HotRootBundle live, IReadOnlyList<PotionModel?> rootBottles,
        IReadOnlyList<PotionModel?> liveBottles, bool victory)
    {
        CombatHotState observed = live.RootState;
        if (victory)
        {
            observed.CombatFlags |= HotCombatFlags.IsInProgress;
            HotCombatEngine.CheckWinCondition(ref observed, live.Rules);
        }
        if (_state.TerminalOutcome != observed.TerminalOutcome
            || ContinuationStamp.CaptureFromHot(in _state, _cold, _rules)
                != ContinuationStamp.CaptureFromHot(in observed, live.RootCold, live.Rules))
            return false;

        for (int slot = 0; slot < rootBottles.Count; slot++)
        {
            PotionModel? original = rootBottles[slot];
            PotionModel? current = slot < liveBottles.Count ? liveBottles[slot] : null;
            bool simulatedOriginal = _state.Potions[slot] != 0
                && (_state.CombatGeneratedPotionMask & (1 << slot)) == 0;
            if (simulatedOriginal != (original != null && ReferenceEquals(current, original)))
                return false;
        }
        return true;
    }

    public bool TryBind(Player player, INetAction action, out HotAction bound)
    {
        bound = default;
        switch (action)
        {
            case NetPlayCardAction play when play.card.ToCardModelOrNull() is { } card
                && TryTarget(play.targetId, out int cardTarget):
                IReadOnlyList<CardModel> hand = player.PlayerCombatState!.Hand.Cards;
                for (int i = 0; i < hand.Count && i < _state.HandCount; i++)
                {
                    if (!ReferenceEquals(hand[i], card))
                        continue;
                    bound = HotAction.PlayCard(i, cardTarget);
                    return true;
                }
                return false;
            case NetUsePotionAction use when use.potionIndex < _state.PotionSlotCount
                && TryTarget(use.targetId, out int potionTarget):
                bound = HotAction.UsePotion((int)use.potionIndex, potionTarget);
                return true;
            case NetEndPlayerTurnAction end when end.turnNumber == Turn:
                bound = HotAction.EndTurn();
                return true;
            default:
                return false;
        }
    }

    public bool TryBind(PlanAction plan, out HotAction bound)
    {
        bound = default;
        if (Turn != plan.Turn || !TryTarget(plan.TargetCombatId, out int target))
            return false;
        switch (plan.Kind)
        {
            case PlanActionKind.EndTurn:
                bound = HotAction.EndTurn();
                return true;
            case PlanActionKind.UsePotion when (uint)plan.PotionSlot < _state.PotionSlotCount
                && _rules.Potions[_state.Potions[plan.PotionSlot]].Entry == plan.PotionId:
                bound = HotAction.UsePotion(plan.PotionSlot, target);
                return true;
            case PlanActionKind.PlayCard:
                int occurrence = plan.CardStateKey.Length == 0 ? plan.CardOccurrence : plan.CardStateOccurrence;
                for (int i = 0; i < _state.HandCount; i++)
                {
                    ref readonly HotCard card = ref _state.Cards[i];
                    if (_rules.Cards[card.CardDefId].Entry != plan.CardId
                        || (plan.CardStateKey.Length != 0
                            && HotContinuationStamp.FormatChoiceCardKey(in card, _cold, _rules) != plan.CardStateKey))
                        continue;
                    if (occurrence-- != 0)
                        continue;
                    bound = HotAction.PlayCard(i, target);
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private bool TryTarget(uint? combatId, out int target)
    {
        target = -1;
        if (combatId == null || combatId == _state.Player.CombatId
            || ((_state.CombatFlags & HotCombatFlags.HasOsty) != 0 && combatId == _state.Osty.CombatId)
            || ((_state.CombatFlags & HotCombatFlags.HasWuppy) != 0 && combatId == _state.Wuppy.CombatId))
            return true;
        for (int i = 0; i < _state.EnemyCount; i++)
        {
            if (_state.Enemies[i].Vital.CombatId != combatId)
                continue;
            target = i;
            return true;
        }
        return false;
    }

    public bool TryStep(HotAction action, IReadOnlyList<WorldlineChoice> choices)
    {
        bool strict = _policy.ConfiguredPotionPolicy == SolverPotionPolicy.Disabled;
        int explicitSlot = action.Kind == HotActionKind.UsePotion ? action.SlotOrHandIdx : -1;
        bool forced = false;
        byte paidCount = 0;
        ushort original = 0;
        if (explicitSlot >= 0 && ((uint)explicitSlot >= _state.PotionSlotCount
            || !HotPotionPolicy.TryClassifyPotionUseForPass(
                in _state, explicitSlot, _state.Potions[explicitSlot], _rules, _rootCosts, in _policy,
                !strict, !strict, true, _explicitUses, -1, out _, out forced, out _, out paidCount, out original)))
        {
            return false;
        }

        HotParallelExpander.AssignDeterministicCardUids(ref _state);
        List<HotChoiceSelection> selections = [];
        HotChoiceSelection[]? options = null;
        Span<byte> multiplicities = stackalloc byte[256];
        int promptIndex = 0;
        int pickIndex = 0;
        for (int i = 0; i <= HotLimits.MaxChoicesPerAction; i++)
        {
            CombatHotState probe = _state;
            HotColdSidecar? cold = _cold;
            HotStepResult step = HotCombatEngine.Step(ref probe, ref cold, _rules, _scratch, action,
                CollectionsMarshal.AsSpan(selections));
            if (!step.NeedsChoice)
            {
                if (!step.Executed || promptIndex != choices.Count)
                    return false;
                if (explicitSlot >= 0)
                {
                    _explicitUses++;
                    _potionUses++;
                    _explicitRootBottles |= original;
                    _usedRootBottles |= original;
                    _forcedUses += forced ? 1 : 0;
                    _paidCost += HotPotionPolicy.ComputePotionSpendHp(
                        in _state, in probe, explicitSlot, _rules, _rootCosts, in _policy);
                    _paidCount += paidCount;
                }
                TrackAutomaticPotions(in probe, explicitSlot);
                _state = probe;
                _cold = cold;
                LastSelections = selections.ToArray();
                _brightestFlameAllowed &= _policy.AllowsBrightestFlame(_state.BrightestFlameMaxHpSpent);
                return true;
            }

            options ??= new HotChoiceSelection[256];
            multiplicities.Clear();
            int count = HotCombatEngine.EnumerateChoiceOptionsWithClasses(
                in probe, cold, _rules, _scratch, options, multiplicities, _policy.NeverPlayCardDefIds);
            if (promptIndex == choices.Count)
            {
                if (count == 1 && options[0].Kind != HotChoiceKind.None
                    && options[0].Kind != HotChoiceKind.GeneratedCard
                    && multiplicities[0] <= _scratch.PendingChoiceMin)
                    selections.Add(options[0]);
                else if (count == 1 && options[0].Kind == HotChoiceKind.None)
                    selections.Add(options[0]);
                else
                    return false;
                continue;
            }

            WorldlineChoice prompt = choices[promptIndex];
            if (prompt.Pile is { } pile && pile != ChoicePile(_scratch.PendingChoiceKind))
                return false;
            if (pickIndex == prompt.Cards.Count)
            {
                if (_scratch.PendingChoiceMin > 0)
                    return false;
                selections.Add(new HotChoiceSelection(HotChoiceKind.None, 0, 0));
                promptIndex++;
                pickIndex = 0;
                continue;
            }
            if (!TrySelect(in probe, cold, options.AsSpan(0, count), prompt.Cards[pickIndex], out var selected))
                return false;
            selections.Add(selected);
            pickIndex++;
            if (pickIndex == prompt.Cards.Count && (_scratch.PendingChoiceMin > 0
                || _scratch.PendingChoiceMax <= pickIndex))
            {
                promptIndex++;
                pickIndex = 0;
            }
        }
        return false;
    }

    private static PileType ChoicePile(HotChoiceKind kind) => kind switch
    {
        HotChoiceKind.HandCard => PileType.Hand,
        HotChoiceKind.DrawPile => PileType.Draw,
        HotChoiceKind.DiscardPile => PileType.Discard,
        HotChoiceKind.ExhaustPile => PileType.Exhaust,
        _ => PileType.None,
    };

    private bool TrySelect(in CombatHotState probe, HotColdSidecar? cold, ReadOnlySpan<HotChoiceSelection> options,
        PlanCardToken card, out HotChoiceSelection selected)
    {
        int generatedOccurrence = card.OptionOccurrence;
        foreach (HotChoiceSelection option in options)
        {
            if (option.Kind == HotChoiceKind.None || _rules.Cards[option.CardDefId].Entry != card.CardId)
                continue;
            if (option.Kind == HotChoiceKind.GeneratedCard)
            {
                if (generatedOccurrence-- != 0)
                    continue;
            }
            else
            {
                int index = HotCombatEngine.FindCardIndexByUidAnyPile(in probe, option.CardUidOrIndex);
                if (index < 0)
                    continue;
                ref readonly HotCard candidate = ref probe.Cards[index];
                if (candidate.UpgradeLevel != card.UpgradeLevel
                    || (card.StateKey.Length != 0
                        && HotContinuationStamp.FormatChoiceCardKey(in candidate, cold, _rules) != card.StateKey))
                    continue;
                // Pile options can be collapsed by state. Only bind a unique state identity.
                if (card.OptionOccurrence != 0)
                    continue;
            }
            selected = option;
            return true;
        }
        selected = default;
        return false;
    }

    private void TrackAutomaticPotions(in CombatHotState after, int explicitSlot)
    {
        for (int slot = 0; slot < _state.PotionSlotCount; slot++)
        {
            if (slot == explicitSlot || _state.Potions[slot] == 0)
                continue;
            ushort bit = (ushort)(1 << slot);
            if (after.Potions[slot] == _state.Potions[slot]
                && ((after.CombatGeneratedPotionMask ^ _state.CombatGeneratedPotionMask) & bit) == 0)
                continue;
            _potionUses++;
            if ((_state.CombatGeneratedPotionMask & bit) == 0)
                _usedRootBottles |= bit;
        }
    }

    public bool TryValue(out WorldlineValue value)
    {
        value = default;
        if (!IsVictory || !_brightestFlameAllowed || !WorldlineComparison.SatisfiesPotionConstraints(
            _policy.ConfiguredPotionPolicy == SolverPotionPolicy.Disabled, _explicitUses, _forcedUses,
            _minimumExplicitPotionUses, _explicitRootBottles, _policy.ForcedPotionSlotMask,
            _policy.DisabledPotionSlotMask))
            return false;

        HotFastSummary summary = HotEvaluator.ExtractStage1(in _state, in _policy);
        int endHeal = HotRouteQuality.RankedPostCombatRelicHeal(
            _policy.PostCombatRelicHeal, true, summary.PlayerHp, summary.PlayerMaxHp);
        int persistentHp = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
            summary.PlayerHp, endHeal, _policy.InitialPlayerHp, summary.PlayerMaxHp, _policy.InitialPlayerMaxHp,
            summary.DeathSaveHpRestored, _policy.EconomicGrowthHp(summary.GrowthHpCredit, summary.AlchemizeCount),
            _policy.StrategicBossHpRelief,
            _policy.IgnoreLongTermRewards, summary.RelicHpCredit, summary.RelicHealingHpCredit,
            summary.FeedCount * _policy.FeedMaxHpPerKill, summary.DeathSaveUseCount, summary.PotionInventoryCreditHp);
        int potionCost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            _paidCost, _paidCount, in _policy);
        value = new(true, summary.DeathSaveUseCount, summary.OutstandingStolen, summary.ForfeitsGold,
            persistentHp, potionCost, _policy.BattleHpLostSoFar + summary.HpLost,
            _policy.BattlePotionsUsedSoFar + _potionUses, summary.Turn)
        {
            PlayerHp = summary.PlayerHp,
            PlayerMaxHp = summary.PlayerMaxHp,
            GrowthHpCredit = summary.GrowthHpCredit,
            RelicHpCredit = summary.RelicHpCredit,
            RelicHealingHpCredit = summary.RelicHealingHpCredit,
            PostCombatRelicHeal = endHeal,
            OriginalPotionsUsedMask = _usedRootBottles,
            ExplicitPotionUses = _explicitUses,
        };
        return true;
    }
}

internal sealed record WorldlineChoice(
    IReadOnlyList<PlanCardToken> Cards, PileType? Pile = null, string Origin = "solver", long Sequence = 0);
