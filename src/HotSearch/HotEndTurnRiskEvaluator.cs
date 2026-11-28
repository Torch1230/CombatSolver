using System.Text;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver.HotSearch;

/// <summary>
/// Standalone Hot-Kernel end-of-turn risk evaluator replacing legacy <c>LiveEndTurnRiskEvaluator</c> / <c>ISolverBackend</c>.
/// Evaluates player turn-end + enemy turn directly via <see cref="HotRootBuilder.BuildFromLive"/>
/// and <see cref="HotCombatEngine.StepEndTurnBeforePlayerStart"/>.
/// </summary>
internal static class HotEndTurnRiskEvaluator
{
    public static LiveEndTurnRiskProjection Evaluate(
        CombatState liveState,
        IReadOnlyList<PlanCardChoice>? turnStartChoices = null)
    {
        HotRootBundle bundle = HotRootBuilder.BuildFromLive(liveState);
        CombatHotState state = bundle.RootState;
        HotColdSidecar? cold = bundle.RootCold;
        HotRules rules = bundle.Rules;

        HotParallelExpander.AssignDeterministicCardUids(ref state);
        return EvaluateHotState(ref state, ref cold, rules, turnStartChoices);
    }

    internal static LiveEndTurnRiskProjection EvaluateHotState(
        ref CombatHotState state,
        ref HotColdSidecar? cold,
        HotRules rules,
        IReadOnlyList<PlanCardChoice>? turnStartChoices = null)
    {
        int hpBefore = state.Player.CurrentHp;
        int hpLostBefore = state.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost];
        string monsterMoves = DescribeActiveEnemyMoves(in state, rules);

        List<PlanCardChoice> relevantChoices = FilterEndTurnChoices(in state, rules, turnStartChoices);
        try
        {
            _ = ResolveEndTurnChoicesFromRoot(
                ref state,
                ref cold,
                rules,
                relevantChoices);
        }
        finally
        {
            HotCombatEngine.ClearPendingChoiceUidFilters();
        }

        int hpAfter = state.Player.CurrentHp;
        int hpLost = Math.Max(0, state.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] - hpLostBefore);
        bool playerDead = state.TerminalOutcome == HotCombatOutcome.Defeat
            || (state.Player.Flags & HotCreatureFlags.Alive) == 0
            || hpAfter <= 0;

        return new LiveEndTurnRiskProjection(hpBefore, hpAfter, hpLost, playerDead, monsterMoves);
    }

    private static List<PlanCardChoice> FilterEndTurnChoices(
        in CombatHotState state,
        HotRules rules,
        IReadOnlyList<PlanCardChoice>? turnStartChoices)
    {
        var relevant = new List<PlanCardChoice>();
        if (turnStartChoices is not { Count: > 0 })
            return relevant;

        for (int i = 0; i < turnStartChoices.Count; i++)
        {
            PlanCardChoice choice = turnStartChoices[i];
            if (choice.Timing is not (PlanChoiceTiming.PlayerTurnEnd or PlanChoiceTiming.EnemyTurn))
                continue;

            // STS2 v0.113.1 WellLaidPlansPower (StackType.Single, ShouldFlush => false) retains
            // the whole hand without prompting a PlayerTurnEnd HandCard choice. Skip any legacy
            // WellLaidPlans choice entries so they never shift scratch.ChoiceCursor for subsequent
            // TurnEnd/EnemyTurn choices (while preserving AutoPostPlay Snap ApplyRetain choices).
            if (choice.Timing == PlanChoiceTiming.PlayerTurnEnd
                && (string.Equals(choice.SourceId, "WELL_LAID_PLANS", StringComparison.Ordinal)
                    || string.Equals(choice.SourceId, "WELL_LAID_PLANS_POWER", StringComparison.Ordinal)
                    || (string.IsNullOrEmpty(choice.SourceId)
                        && choice.Effect == PlanChoiceEffect.ApplyRetain
                        && HotCombatEngine.GetPowerAmountById(in state, rules, ownerSlot: 0, HotPowerId.WellLaidPlansPower) > 0)))
            {
                continue;
            }

            relevant.Add(choice);
        }

        return relevant;
    }

    private static HotChoiceSelection[] ResolveEndTurnChoicesFromRoot(
        ref CombatHotState state,
        ref HotColdSidecar? cold,
        HotRules rules,
        List<PlanCardChoice> relevantChoices)
    {
        var selections = new List<HotChoiceSelection>(HotLimits.MaxChoicesPerAction);
        var usedInPrompt = new HashSet<ushort>();
        HotExecScratch probeScratch = new();
        int promptIdx = 0;
        int cardInPromptIdx = 0;
        int activeGroupSeq = 0;

        for (int guard = 0; guard <= HotLimits.MaxChoicesPerAction; guard++)
        {
            CombatHotState probeState = state;
            HotColdSidecar? probeCold = cold;
            HotStepResult res = HotCombatEngine.StepEndTurnBeforePlayerStart(
                ref probeState,
                ref probeCold,
                rules,
                probeScratch,
                selections.ToArray());

            if (!res.NeedsChoice)
            {
                if (!res.Executed)
                    throw new InvalidOperationException("结束回合复核未能执行步进。");

                if (activeGroupSeq != 0)
                {
                    if (promptIdx >= relevantChoices.Count
                        || cardInPromptIdx < relevantChoices[promptIdx].Cards.Count)
                    {
                        throw new InvalidOperationException("结束回合复核选牌组尚未消费完毕。");
                    }
                    promptIdx++;
                    cardInPromptIdx = 0;
                    activeGroupSeq = 0;
                    usedInPrompt.Clear();
                }

                if (promptIdx < relevantChoices.Count)
                {
                    throw new InvalidOperationException(
                        $"结束回合复核存在未消费的选牌计划 '{relevantChoices[promptIdx].SourceId}'。");
                }

                state = probeState;
                cold = probeCold;
                return selections.ToArray();
            }

            if (guard == HotLimits.MaxChoicesPerAction)
                break;

            int currentGroupSeq = probeScratch.PendingChoiceGroupSeq;
            if (activeGroupSeq != 0 && currentGroupSeq != activeGroupSeq)
            {
                if (promptIdx >= relevantChoices.Count
                    || cardInPromptIdx < relevantChoices[promptIdx].Cards.Count)
                {
                    throw new InvalidOperationException(
                        $"结束回合选牌提示 '{relevantChoices[Math.Min(promptIdx, relevantChoices.Count - 1)].SourceId}' 候选未全部消费即进入下一提示组。");
                }
                promptIdx++;
                cardInPromptIdx = 0;
                activeGroupSeq = 0;
                usedInPrompt.Clear();
            }

            if (promptIdx >= relevantChoices.Count)
                throw new InvalidOperationException("结束回合复核产生了路线未提供的选牌。");

            PlanCardChoice currentPrompt = relevantChoices[promptIdx];
            if (activeGroupSeq != 0 && currentGroupSeq == activeGroupSeq && cardInPromptIdx >= currentPrompt.Cards.Count)
            {
                if (probeScratch.PendingChoiceMin == 0)
                {
                    selections.Add(new HotChoiceSelection(HotChoiceKind.None, 0, 0));
                    promptIdx++;
                    cardInPromptIdx = 0;
                    activeGroupSeq = 0;
                    usedInPrompt.Clear();
                    continue;
                }
                throw new InvalidOperationException(
                    $"结束回合选牌提示 '{currentPrompt.SourceId}' 候选数量不足。");
            }

            if (activeGroupSeq == 0 && currentPrompt.Cards.Count == 0)
            {
                if (probeScratch.PendingChoiceMin > 0)
                {
                    throw new InvalidOperationException(
                        $"结束回合必选提示 '{currentPrompt.SourceId}' 收到了空选牌。");
                }
                ValidatePromptCompatibility(in probeState, rules, probeScratch, probeScratch.PendingChoiceKind, currentPrompt);
                selections.Add(new HotChoiceSelection(HotChoiceKind.None, 0, 0));
                promptIdx++;
                cardInPromptIdx = 0;
                activeGroupSeq = 0;
                usedInPrompt.Clear();
                continue;
            }

            if (cardInPromptIdx >= currentPrompt.Cards.Count)
            {
                throw new InvalidOperationException(
                    $"结束回合选牌提示 '{currentPrompt.SourceId}' 候选数量不足。");
            }

            ValidatePromptCompatibility(in probeState, rules, probeScratch, probeScratch.PendingChoiceKind, currentPrompt);
            PlanCardToken token = currentPrompt.Cards[cardInPromptIdx];
            HotChoiceKind pendingKind = probeScratch.PendingChoiceKind;
            HotChoiceSelection matched;

            if (pendingKind == HotChoiceKind.GeneratedCard)
            {
                matched = ResolveGeneratedChoiceToken(rules, token);
            }
            else
            {
                if (!TryResolveChoiceToken(
                        in probeState,
                        probeCold,
                        rules,
                        probeScratch,
                        pendingKind,
                        token,
                        usedInPrompt,
                        out matched))
                {
                    throw new InvalidOperationException(
                        $"结束回合复核无法确认选牌 '{token.CardId}+{token.UpgradeLevel}' " +
                        $"(srcOcc={token.SourceOccurrence}, optOcc={token.OptionOccurrence})。");
                }
                if (matched.CardUidOrIndex != 0)
                    usedInPrompt.Add(matched.CardUidOrIndex);
            }

            selections.Add(matched);
            activeGroupSeq = currentGroupSeq;
            cardInPromptIdx++;
        }

        throw new InvalidOperationException("结束回合复核超出最大嵌套选牌步数上限。");
    }

    private static void ValidatePromptCompatibility(
        in CombatHotState probeState,
        HotRules rules,
        HotExecScratch probeScratch,
        HotChoiceKind pendingKind,
        PlanCardChoice currentPrompt)
    {
        PlanChoiceTiming expectedTiming = probeState.CurrentSide == HotCombatSide.Enemy
            ? PlanChoiceTiming.EnemyTurn
            : PlanChoiceTiming.PlayerTurnEnd;
        if (currentPrompt.Timing != expectedTiming)
        {
            throw new InvalidOperationException(
                $"结束回合选牌时序不匹配：期望 '{expectedTiming}'，实际 '{currentPrompt.Timing}'。");
        }

        MegaCrit.Sts2.Core.Entities.Cards.PileType expectedPile = pendingKind switch
        {
            HotChoiceKind.HandCard => MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand,
            HotChoiceKind.DrawPile => MegaCrit.Sts2.Core.Entities.Cards.PileType.Draw,
            HotChoiceKind.DiscardPile => MegaCrit.Sts2.Core.Entities.Cards.PileType.Discard,
            HotChoiceKind.ExhaustPile => MegaCrit.Sts2.Core.Entities.Cards.PileType.Exhaust,
            _ => MegaCrit.Sts2.Core.Entities.Cards.PileType.None,
        };
        if (currentPrompt.SourcePile != expectedPile)
        {
            throw new InvalidOperationException(
                $"结束回合选牌牌堆不匹配：期望 '{expectedPile}'，实际 '{currentPrompt.SourcePile}'。");
        }

        string actualSource = NormalizeChoiceSourceEntry(currentPrompt.SourceId);
        ushort sourceCardDefId = probeScratch.PendingChoiceSourceCardDefId;
        if (sourceCardDefId > 0 && sourceCardDefId < rules.Cards.Length)
        {
            string expectedSource = rules.Cards[sourceCardDefId].Entry;
            if (string.IsNullOrEmpty(actualSource)
                || !string.Equals(actualSource, expectedSource, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"结束回合选牌来源不匹配：期望 '{expectedSource}'，实际 '{currentPrompt.SourceId}'。");
            }
            return;
        }

        if (probeState.CurrentSide == HotCombatSide.Enemy
            && pendingKind == HotChoiceKind.GeneratedCard
            && HasLivingMonster(in probeState, rules, HotMonsterId.KnowledgeDemon))
        {
            if (!string.IsNullOrEmpty(actualSource)
                && !string.Equals(actualSource, "KNOWLEDGE_DEMON", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"结束回合敌方选牌来源不匹配：期望 'KNOWLEDGE_DEMON'，实际 '{currentPrompt.SourceId}'。");
            }
            return;
        }

        if (probeState.CurrentSide == HotCombatSide.Player
            && pendingKind == HotChoiceKind.DrawPile
            && HotCombatEngine.GetPowerAmountById(in probeState, rules, ownerSlot: 0, HotPowerId.StratagemPower) > 0)
        {
            ushort stratDefId = rules.GetPowerDefId(HotPowerId.StratagemPower);
            string stratEntry = stratDefId > 0 && stratDefId < rules.Powers.Length
                ? rules.Powers[stratDefId].Entry
                : "STRATAGEM_POWER";
            if (!string.IsNullOrEmpty(actualSource)
                && !string.Equals(actualSource, stratEntry, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"结束回合牌库选牌来源不匹配：期望 '{stratEntry}'，实际 '{currentPrompt.SourceId}'。");
            }
            return;
        }

        if (!string.IsNullOrEmpty(actualSource) && rules.CardDefIdByEntry.ContainsKey(actualSource))
        {
            throw new InvalidOperationException(
                $"结束回合非卡牌选牌不能匹配卡牌来源 '{currentPrompt.SourceId}'。");
        }
    }

    private static string NormalizeChoiceSourceEntry(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return string.Empty;
        string trimmed = sourceId.Trim();
        int dot = trimmed.LastIndexOf('.');
        return dot >= 0 && dot + 1 < trimmed.Length ? trimmed[(dot + 1)..] : trimmed;
    }

    private static bool HasLivingMonster(
        in CombatHotState state,
        HotRules rules,
        HotMonsterId monsterId)
    {
        for (int i = 0; i < state.RosterCount; i++)
        {
            byte eSlot = state.ActiveEnemyRoster[i];
            ref readonly HotEnemy enemy = ref state.Enemies[eSlot];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0)
                continue;
            if (enemy.MonsterDefId > 0
                && enemy.MonsterDefId < rules.Monsters.Length
                && rules.Monsters[enemy.MonsterDefId].MonsterId == monsterId)
            {
                return true;
            }
        }
        return false;
    }

    private static HotChoiceSelection ResolveGeneratedChoiceToken(HotRules rules, PlanCardToken token)
    {
        ReadOnlySpan<ushort> genOpts = HotCombatEngine.GetPendingGeneratedChoiceOptions();
        int seenMatch = 0;
        for (int i = 0; i < genOpts.Length; i++)
        {
            ushort defId = genOpts[i];
            if (defId == 0 || defId >= rules.Cards.Length)
                continue;
            if (!string.Equals(rules.Cards[defId].Entry, token.CardId, StringComparison.Ordinal))
                continue;
            if (seenMatch == token.OptionOccurrence)
                return new HotChoiceSelection(HotChoiceKind.GeneratedCard, (ushort)i, defId);
            seenMatch++;
        }

        throw new InvalidOperationException(
            $"结束回合衍生选牌未找到 '{token.CardId}' (optOcc={token.OptionOccurrence})。");
    }

    private static string DescribeActiveEnemyMoves(in CombatHotState s, HotRules rules)
    {
        if (s.RosterCount == 0)
            return string.Empty;

        StringBuilder sb = new(64);
        for (int r = 0; r < s.RosterCount; r++)
        {
            byte eSlot = s.ActiveEnemyRoster[r];
            ref readonly HotEnemy enemy = ref s.Enemies[eSlot];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0)
                continue;

            if (sb.Length > 0)
                sb.Append(',');

            string monsterEntry = enemy.MonsterDefId > 0 && enemy.MonsterDefId < rules.Monsters.Length
                ? rules.Monsters[enemy.MonsterDefId].Entry
                : (eSlot < rules.EnemyMonsterEntries.Length ? rules.EnemyMonsterEntries[eSlot] : "?");

            HotMonsterMachine? machine = rules.GetMonsterMachine(enemy.MonsterDefId);
            string moveId = machine != null && enemy.CurrentMoveNode >= 0 && enemy.CurrentMoveNode < machine.Nodes.Length
                ? machine.Nodes[enemy.CurrentMoveNode].MoveId
                : "null";

            sb.Append(monsterEntry).Append(':').Append(moveId);
        }
        return sb.ToString();
    }

    private readonly record struct MatchedCandidate(
        ushort CardUid,
        ushort CardDefId,
        int SourceOccurrence,
        int OptionOccurrence,
        string StateKey,
        bool AlreadySelected);

    internal static bool TryResolveChoiceToken(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        HotChoiceKind kind,
        PlanCardToken token,
        out HotChoiceSelection selection)
    {
        HotExecScratch emptyScratch = new();
        return TryResolveChoiceToken(in s, cold, rules, emptyScratch, kind, token, null, out selection);
    }

    internal static bool TryResolveChoiceToken(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        HotExecScratch scratch,
        HotChoiceKind kind,
        PlanCardToken token,
        IReadOnlySet<ushort>? alreadySelectedUids,
        out HotChoiceSelection selection)
    {
        HotPileKind? maybePile = kind switch
        {
            HotChoiceKind.HandCard => HotPileKind.Hand,
            HotChoiceKind.DrawPile => HotPileKind.Draw,
            HotChoiceKind.DiscardPile => HotPileKind.Discard,
            HotChoiceKind.ExhaustPile => HotPileKind.Exhaust,
            _ => null,
        };
        if (maybePile is not { } pile)
        {
            selection = default;
            return false;
        }

        ReadOnlySpan<ushort> allowedUids = scratch.NeedsChoice
            ? HotCombatEngine.GetPendingFilteredChoiceUids()
            : ReadOnlySpan<ushort>.Empty;
        ReadOnlySpan<ushort> excludedUids = scratch.NeedsChoice
            ? HotCombatEngine.GetPendingExcludedChoiceUids()
            : ReadOnlySpan<ushort>.Empty;
        ushort sourceDefId = scratch.PendingChoiceSourceCardDefId;
        HotCustomCardId filterSource = sourceDefId > 0 && sourceDefId < rules.Cards.Length
            ? rules.Cards[sourceDefId].CardId
            : HotCustomCardId.None;

        int start = HotPiles.ZoneStart(in s, pile);
        int count = HotPiles.ZoneCount(in s, pile);
        if (filterSource == HotCustomCardId.KiChant && pile == HotPileKind.Draw)
        {
            int topLimit = scratch.PendingChoiceMax > 0 ? scratch.PendingChoiceMax : 3;
            if (count > topLimit)
                count = topLimit;
        }

        var matches = new List<MatchedCandidate>(4);
        int sourceOcc = 0;
        int optionOcc = 0;

        for (int i = 0; i < count; i++)
        {
            ref readonly HotCard card = ref s.Cards[start + i];
            HotCardDef def = rules.Cards[card.CardDefId];
            if (!string.Equals(def.Entry, token.CardId, StringComparison.Ordinal)
                || card.UpgradeLevel != token.UpgradeLevel)
            {
                continue;
            }

            bool isPromptCandidate = (allowedUids.IsEmpty || ContainsUid(allowedUids, card.CardUid))
                && (excludedUids.IsEmpty || !ContainsUid(excludedUids, card.CardUid))
                && HotCombatEngine.MatchesChoiceFilter(in s, in card, rules, filterSource);

            if (isPromptCandidate)
            {
                bool alreadySelected = alreadySelectedUids != null && alreadySelectedUids.Contains(card.CardUid);
                string key = HotContinuationStamp.FormatChoiceCardKey(in card, cold, rules);
                matches.Add(new MatchedCandidate(
                    card.CardUid,
                    card.CardDefId,
                    sourceOcc,
                    optionOcc,
                    key,
                    alreadySelected));
                optionOcc++;
            }

            sourceOcc++;
        }

        if (matches.Count == 0)
        {
            selection = default;
            return false;
        }

        if (!string.IsNullOrEmpty(token.StateKey))
        {
            string expectedPrefix = $"{token.CardId}+{token.UpgradeLevel}|";
            if (!token.StateKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                selection = default;
                return false;
            }
        }

        if (matches.Count == 1)
        {
            MatchedCandidate sole = matches[0];
            int soleOccurrence = Math.Max(0, token.OptionOccurrence);
            if (soleOccurrence == 0 && !sole.AlreadySelected)
            {
                selection = new HotChoiceSelection(kind, sole.CardUid, sole.CardDefId);
                return true;
            }
            selection = default;
            return false;
        }

        string firstKey = matches[0].StateKey;
        bool allKeysIdentical = true;
        for (int i = 1; i < matches.Count; i++)
        {
            if (!string.Equals(firstKey, matches[i].StateKey, StringComparison.Ordinal))
            {
                allKeysIdentical = false;
                break;
            }
        }

        if (allKeysIdentical)
        {
            if (!TryMatchConsistentOccurrence(matches, token.SourceOccurrence, token.OptionOccurrence, out MatchedCandidate matchedIdentical))
            {
                selection = default;
                return false;
            }
            selection = new HotChoiceSelection(kind, matchedIdentical.CardUid, matchedIdentical.CardDefId);
            return true;
        }

        if (string.IsNullOrEmpty(token.StateKey))
        {
            selection = default;
            return false;
        }

        int rawOccurrence = Math.Max(0, token.OptionOccurrence);
        if (rawOccurrence < matches.Count)
        {
            MatchedCandidate rawCand = matches[rawOccurrence];
            if (!rawCand.AlreadySelected
                && string.Equals(rawCand.StateKey, token.StateKey, StringComparison.Ordinal))
            {
                selection = new HotChoiceSelection(kind, rawCand.CardUid, rawCand.CardDefId);
                return true;
            }
        }

        for (int m = 0; m < matches.Count; m++)
        {
            if (m == rawOccurrence)
                continue;
            MatchedCandidate cand = matches[m];
            if (!cand.AlreadySelected
                && string.Equals(cand.StateKey, token.StateKey, StringComparison.Ordinal))
            {
                selection = new HotChoiceSelection(kind, cand.CardUid, cand.CardDefId);
                return true;
            }
        }

        selection = default;
        return false;
    }

    private static bool TryMatchConsistentOccurrence(
        List<MatchedCandidate> matches,
        int sourceOccurrence,
        int optionOccurrence,
        out MatchedCandidate picked)
    {
        bool hasSrc = sourceOccurrence >= 0;
        bool hasOpt = optionOccurrence >= 0;
        if (!hasSrc && !hasOpt)
        {
            picked = default;
            return false;
        }

        int srcIdx = -1;
        int optIdx = -1;
        for (int i = 0; i < matches.Count; i++)
        {
            if (matches[i].AlreadySelected)
                continue;
            if (hasSrc && matches[i].SourceOccurrence == sourceOccurrence)
                srcIdx = i;
            if (hasOpt && matches[i].OptionOccurrence == optionOccurrence)
                optIdx = i;
        }

        int resolvedIdx = (hasSrc, hasOpt) switch
        {
            (true, true) => (srcIdx >= 0 && srcIdx == optIdx) ? srcIdx : -1,
            (true, false) => srcIdx,
            (false, true) => optIdx,
            (false, false) => -1,
        };
        if (resolvedIdx < 0)
        {
            picked = default;
            return false;
        }

        picked = matches[resolvedIdx];
        return true;
    }

    private static bool ContainsUid(ReadOnlySpan<ushort> uids, ushort target)
    {
        for (int i = 0; i < uids.Length; i++)
        {
            if (uids[i] == target)
                return true;
        }
        return false;
    }
}
