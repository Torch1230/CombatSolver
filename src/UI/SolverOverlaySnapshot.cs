using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

internal enum SolverOverlayTone
{
    Accent,
    Success,
    Danger,
}

internal enum SolverOverlayActionVisualKind
{
    Other,
    Attack,
    Skill,
    Power,
    Negative,
    Potion,
}

internal sealed record SolverOverlayActionSnapshot(
    string Title,
    string TargetName,
    string? ChoiceText,
    IReadOnlyList<string> RelicLabels,
    IReadOnlyList<string> Kills,
    string Tooltip,
    SolverOverlayActionVisualKind VisualKind,
    int ReplayCount,
    SolverActionTextIdentity? TextIdentity = null)
{
    public StateFingerprint CycleIdentity { get; init; }

    public bool HasSamePresentation(SolverOverlayActionSnapshot other)
        => CycleIdentity == other.CycleIdentity && Title == other.Title && TargetName == other.TargetName
            && ChoiceText == other.ChoiceText && Tooltip == other.Tooltip
            && VisualKind == other.VisualKind && ReplayCount == other.ReplayCount
            && RelicLabels.SequenceEqual(other.RelicLabels)
            && Kills.SequenceEqual(other.Kills)
            && (ReferenceEquals(TextIdentity, other.TextIdentity)
                || TextIdentity?.HasSameIdentity(other.TextIdentity) == true);
}

internal sealed record SolverOverlayTurnSnapshot(
    int Turn,
    IReadOnlyList<string> TurnStartChoices,
    IReadOnlyList<SolverOverlayActionSnapshot> Actions,
    SolverOverlayActionSnapshot? EndTurnAction,
    int? EnemyHpDamageLost,
    int HpLoss,
    int HpRecovered,
    int EnergyLeft,
    bool CombatEnded);

internal sealed record SolverOverlaySnapshot(
    int StartTurnNumber,
    string StatusText,
    SolverOverlayTone StatusTone,
    string SummaryText,
    string ReviewSummaryText,
    int ProjectedBattlePotionCount,
    int ProjectedBattleHpLost,
    bool ProjectedBattleHpLossKnown,
    string HpOutcomeText,
    int RouteHpRecovered,
    int RoutePostCombatRelicHeal,
    bool OnlyDeathRoutesFound,
    IReadOnlyList<SolverOverlayTurnSnapshot> Turns,
    string DetailsText,
    bool HasRisk,
    string? SearchLimitWarningText)
{
    public string? UnrecoveredLootText { get; init; }
    public string? StatusContextText { get; init; }
    internal static (int ProjectedLoss, int TotalRecovered) BattleHpTotalsForDisplay(
        int lostSoFar, int recoveredSoFar,
        IReadOnlyDictionary<int, int> lossByTurn,
        IReadOnlyDictionary<int, int> recoveredByTurn,
        int startTurnNumber)
        => (lostSoFar + lossByTurn.Where(item => item.Key >= startTurnNumber).Sum(item => item.Value),
            recoveredSoFar + recoveredByTurn.Where(item => item.Key >= startTurnNumber).Sum(item => item.Value));
    public string? RewardOutcomeText { get; init; }
    public string? UsedPotionOutcomeText { get; init; }
    public string? PlannedPotionOutcomeText { get; init; }
    public bool PendingTurnSetup { get; init; }
    public bool IsPreliminary { get; init; }
    public bool CandidateWon { get; init; }
    public InCombatBackendDisplaySnapshot? BackendDisplay { get; init; }
    public IReadOnlyList<SolverStrategyOutcome> StrategyOutcomes { get; init; } = [];
    public static SolverOverlaySnapshot Capture(SolverResult result, bool unexpectedReplan)
        => CaptureWithReviewedWorldlines(result, unexpectedReplan, reviewedWorldlinesTotal: 0);

    internal static SolverOverlaySnapshot CaptureWithReviewedWorldlines(
        SolverResult result,
        bool unexpectedReplan,
        long reviewedWorldlinesTotal)
        => Capture(
            result,
            result.StartTurnNumber,
            unexpectedReplan,
            pendingTurnSetup: false,
            reviewedWorldlinesTotal,
            observedBattleDamage: null);

    public static SolverOverlaySnapshot CapturePendingTurnSetup(
        SolverResult result,
        BattleDamageSnapshot observedBattleDamage,
        int turn,
        bool unexpectedReplan,
        long reviewedWorldlinesTotal = 0)
        => Capture(result, turn, unexpectedReplan, pendingTurnSetup: true,
            reviewedWorldlinesTotal, observedBattleDamage);


    public static SolverOverlaySnapshot CaptureCurrentTurn(SolverCurrentTurnPreview preview)
    {
        SolverOverlayActionSnapshot[] actions = preview.Actions
            .Where(action => action.IsExecutable)
            .Select(action => CaptureAction(action, []))
            .ToArray();
        PlanAction? endTurn = preview.Actions
            .LastOrDefault(action => action.Kind == PlanActionKind.EndTurn);
        SolverOverlayTurnSnapshot currentTurn = new(
            preview.Turn,
            TurnStartChoices: FormatTurnStartChoices(preview.TurnStartChoices),
            actions,
            endTurn == null ? null : CaptureAction(endTurn, [], actions.Length == 0),
            EnemyHpDamageLost: preview.EnemyHpLost,
            preview.HpLost,
            preview.HpRecovered,
            preview.EnergyLeft,
            preview.CombatEnded);
        SolverOverlayTurnSnapshot[] turns = preview.FrontierTurns is { Count: > 0 } frontier
            ? frontier.Select(BuildOverlayTurn).ToArray()
            : [currentTurn];
        int furthestTurn = preview.FrontierTurns is { Count: > 0 } frontierTurns
            ? frontierTurns[^1].Turn
            : preview.Turn;
        bool combatEnded = turns.Any(turn => turn.CombatEnded);
        int projectedBattleHpLost = combatEnded
            ? turns.Sum(turn => turn.HpLoss)
            : 0;
        string outcome = combatEnded
            ? SolverText.Format($"预计战损 {projectedBattleHpLost} HP")
            : SolverText.Get("预计战损 未知");
        return new SolverOverlaySnapshot(
            preview.Turn,
            SolverText.Format($"搜索前沿预览 · 已规划至第 {furthestTurn} 回合"),
            SolverOverlayTone.Accent,
            string.Empty,
            string.Empty,
            preview.Actions.Count(action => action.Kind == PlanActionKind.UsePotion),
            projectedBattleHpLost,
            combatEnded,
            outcome,
            RouteHpRecovered: turns.Sum(turn => turn.HpRecovered),
            RoutePostCombatRelicHeal: 0,
            OnlyDeathRoutesFound: false,
            turns,
            DetailsText: string.Empty,
            HasRisk: false,
            SearchLimitWarningText: null);
    }

    public static SolverOverlaySnapshot CaptureSpeculativeRoute(
        SolverSpeculativeRoutePreview preview)
    {
        if (preview.Turns.Count == 0)
            throw new InvalidOperationException("动态候选路线没有可展示回合。");
        SolverOverlayTurnSnapshot[] turns = preview.Turns
            .Select(BuildOverlayTurn)
            .ToArray();
        int furthestTurn = turns[^1].Turn;
        bool won = preview.Won && preview.CombatEndedTurn.HasValue;
        string hpOutcomeText;
        string summaryText;
        SolverOverlayTone tone;
        if (won)
        {
            int endedTurn = preview.CombatEndedTurn!.Value;
            int totalPotions = preview.ProjectedBattlePotionCount;
            string summaryColor = preview.ProjectedBattleHpLost == 0
                ? SolverUiTokens.Palette.SuccessHex
                : SolverUiTokens.Palette.WarningHex;
            summaryText = totalPotions > 0
                ? SolverText.Format($"[color={summaryColor}]当前最优胜局：第 {endedTurn} 回合结束 · 掉 {preview.ProjectedBattleHpLost} HP · 用 {totalPotions} 药[/color]")
                : SolverText.Format($"[color={summaryColor}]当前最优胜局：第 {endedTurn} 回合结束 · 掉 {preview.ProjectedBattleHpLost} HP · 0 药[/color]");
            hpOutcomeText = preview.ProjectedBattleHpLost > 0 || preview.BattleHpLostSoFar > 0
                ? SolverText.Format($"本局扣血  已 {preview.BattleHpLostSoFar}    预计 {preview.ProjectedBattleHpLost} HP")
                : SolverText.Get("本局扣血  0 HP");
            tone = preview.ProjectedBattleHpLost == 0 ? SolverOverlayTone.Success : SolverOverlayTone.Accent;
        }
        else
        {
            bool deathOnly = !preview.Survives || preview.OnlyDeathRoutesFound;
            summaryText = deathOnly
                ? SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}]暂未找到生还路线[/color]")
                : SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]推演中（暂未完胜 · 已至第 {furthestTurn} 回合）[/color]");
            hpOutcomeText = SolverText.Format($"本局已扣血 {preview.BattleHpLostSoFar} HP（终局待定）");
            tone = deathOnly ? SolverOverlayTone.Danger : SolverOverlayTone.Accent;
        }

        string? rewardOutcomeText = won && preview.PotionRewardOutlook.Enabled
            ? RewardOutcome(preview.PotionRewardOutlook)
            : null;

        return new SolverOverlaySnapshot(
            preview.StartTurnNumber,
            SolverText.Format($"求解器当前考虑 · 已演化至第 {furthestTurn} 回合"),
            tone,
            summaryText,
            string.Empty,
            preview.ProjectedBattlePotionCount,
            preview.ProjectedBattleHpLost,
            ProjectedBattleHpLossKnown: won,
            hpOutcomeText,
            RouteHpRecovered: preview.RouteHpRecovered > 0
                ? preview.RouteHpRecovered
                : turns.Sum(turn => turn.HpRecovered),
            RoutePostCombatRelicHeal: preview.RoutePostCombatRelicHeal,
            OnlyDeathRoutesFound: !won && (!preview.Survives || preview.OnlyDeathRoutesFound),
            turns,
            DetailsText: string.Empty,
            HasRisk: preview.HasRisk,
            SearchLimitWarningText: null)
        {
            CandidateWon = won,
            RewardOutcomeText = rewardOutcomeText,
            UsedPotionOutcomeText = UsedPotionOutcome(
                preview.BattlePotionsUsedSoFar,
                preview.BattlePotionIdsUsedSoFar),
            PlannedPotionOutcomeText = PlannedPotionOutcome(
                preview.PlannedPotionIds,
                preview.BattlePotionsUsedSoFar,
                speculativeUnwon: !won),
            StrategyOutcomes = won
                ? SolverStrategyOutcomeText.Capture(
                    preview.RelicCounters,
                    preview.GrowthRewards,
                    preview.AllEnemiesDead)
                : [],
            UnrecoveredLootText = DescribeUnrecoveredLoot(
                preview.OutstandingStolenResource,
                preview.UnrecoveredGold,
                preview.UnrecoveredCards,
                preview.ForfeitsEncounterGold),
        };
    }

    private static SolverOverlayTurnSnapshot BuildOverlayTurn(SolverFrontierTurn frontier)
    {
        SolverOverlayActionSnapshot[] frontierActions = frontier.Actions
            .Where(action => action.IsExecutable)
            .Select(action => CaptureAction(action, []))
            .ToArray();
        PlanAction? frontierEndTurn = frontier.Actions
            .LastOrDefault(action => action.Kind == PlanActionKind.EndTurn);
        return new SolverOverlayTurnSnapshot(
            frontier.Turn,
            TurnStartChoices: FormatTurnStartChoices(frontier.TurnStartChoices),
            frontierActions,
            frontierEndTurn == null ? null : CaptureAction(frontierEndTurn, [], frontierActions.Length == 0),
            EnemyHpDamageLost: frontier.EnemyHpLost,
            frontier.HpLost,
            frontier.HpRecovered,
            frontier.EnergyLeft,
            frontier.CombatEnded);
    }

    private static SolverOverlaySnapshot Capture(
        SolverResult result,
        int startTurnNumber,
        bool unexpectedReplan,
        bool pendingTurnSetup,
        long reviewedWorldlinesTotal,
        BattleDamageSnapshot? observedBattleDamage)
    {
        int searchedTurns = result.StartTurnNumber + result.SearchedTurns - startTurnNumber;
        if (result.CombatEndedTurn is { } endedTurn && endedTurn >= startTurnNumber)
            searchedTurns = Math.Min(searchedTurns, endedTurn - startTurnNumber + 1);
        if (searchedTurns <= 0)
        {
            throw new InvalidOperationException(
                $"既有路线不包含等待选择的第 {startTurnNumber} 回合。");
        }
        IReadOnlyList<string> unmirrored = result.UnmirroredDetails().ToArray();
        IReadOnlyList<string> compensated = result.CompensatedDetails().ToArray();
        bool hasRisk = !result.Forecast.IsExactForModeledDamage
            || unmirrored.Count > 0
            || compensated.Count > 0;
        string confidence = ConfidenceText(result);
        bool isEventDefeat = result.BoundaryReason == SearchBoundaryReason.EventDefeat;
        SolverOverlayTone statusTone = pendingTurnSetup
            ? SolverOverlayTone.Accent
            : result.IsPreliminary
                ? (isEventDefeat ? SolverOverlayTone.Danger : SolverOverlayTone.Accent)
                : isEventDefeat
                    ? SolverOverlayTone.Danger
                    : result.ProjectedBattleHpLossIncrease > 0
                        ? SolverOverlayTone.Danger
                        : result.WasReused || result.WasRestoredFromCache
                            ? SolverOverlayTone.Success
                            : SolverOverlayTone.Accent;
        string statusText = pendingTurnSetup
            ? SolverText.Get("等待回合开始选择")
            : result.IsPreliminary
                ? SolverText.Get("深化中…")
                : isEventDefeat
                    ? SolverText.Get("事件挑战失败")
                    : result.ProjectedBattleHpLossIncrease > 0
                        ? SolverText.Get("重算后战损上升")
                        : result.WasRestoredFromCache
                            ? SolverText.Get("路线已恢复")
                            : result.WasReused
                                ? SolverText.Get("方案已复用")
                                : SolverText.Get("方案就绪");
        string summaryText = isEventDefeat
            ? $"[color={SolverUiTokens.Palette.DangerHex}]{SolverText.Get("事件挑战失败")}  │  {confidence}[/color]"
            : result.CombatEndedTurn == startTurnNumber
                ? SolverText.Format($"[color={SolverUiTokens.Palette.SuccessHex}]本回合结束战斗  │  {confidence}[/color]")
                : SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]预计路线 [b]{searchedTurns}[/b] 回合  │  {confidence}[/color]");
        double searchElapsedSeconds = result.TotalSearchElapsed.TotalSeconds;
        long searchWorldlines = result.TotalExpandedNodes > 0
            ? result.TotalExpandedNodes
            : (result.ExpandedNodes > 0 ? result.ExpandedNodes : reviewedWorldlinesTotal);
        long searchSpeed = searchElapsedSeconds > 0d
            ? (long)Math.Round(searchWorldlines / searchElapsedSeconds)
            : 0L;
        string statusContextText = result.WasRestoredFromCache
            ? SolverText.Format($"第 {startTurnNumber} 回合 · 路线已恢复")
            : result.WasReused
                ? SolverText.Format($"第 {startTurnNumber} 回合 · 路线已复用")
                : SolverText.Format($"第 {startTurnNumber} 回合");
        string reviewSummaryText = result.WasRestoredFromCache
            ? SolverText.Get("已恢复本场战斗记录的路线")
            : result.WasReused
                ? SolverText.Format($"已查阅 {reviewedWorldlinesTotal:N0} 条世界线")
                : searchSpeed > 0
                    ? SolverText.Format($"已查阅 {reviewedWorldlinesTotal:N0} 条世界线（{searchSpeed:N0} 条/s）· 已用 {result.TotalSearchElapsed.TotalSeconds:F1} s")
                    : SolverText.Format($"已查阅 {reviewedWorldlinesTotal:N0} 条世界线 · 已用 {result.TotalSearchElapsed.TotalSeconds:F1} s");
        bool projectedBattleHpLossKnown = result.CombatEndedTurn.HasValue;
        int alreadyLost = observedBattleDamage?.HpLostSoFar ?? result.BattleHpLostSoFar;
        int alreadyRecovered = observedBattleDamage?.HpRecoveredOrGainedSoFar
            ?? result.BattleHpRecoveredOrGainedSoFar;
        (int projectedLost, int routeHpRecovered) = BattleHpTotalsForDisplay(
            alreadyLost, alreadyRecovered,
            result.HpLostByTurn, result.HpRecoveredByTurn, startTurnNumber);
        string hpOutcomeText = !projectedBattleHpLossKnown
            ? SolverText.Get("预计战损 未知")
            : projectedLost > 0 || alreadyLost > 0
                ? result.ProjectedBattleHpLossIncrease > 0
                    ? SolverText.Format($"本局扣血  已 {alreadyLost}    预计 {projectedLost} HP    重算增加 {result.ProjectedBattleHpLossIncrease} HP")
                    : SolverText.Format($"本局扣血  已 {alreadyLost}    预计 {projectedLost} HP")
                : SolverText.Get("本局扣血  0 HP");

        SolverOverlayTurnSnapshot[] turns = Enumerable.Range(0, searchedTurns)
            .Select(index => CaptureTurn(result, startTurnNumber + index))
            .ToArray();
        return new SolverOverlaySnapshot(
            startTurnNumber,
            statusText,
            statusTone,
            summaryText,
            reviewSummaryText,
            result.ProjectedBattlePotionCount,
            projectedLost,
            projectedBattleHpLossKnown,
            hpOutcomeText,
            routeHpRecovered,
            result.PostCombatRelicHeal,
            result.OnlyDeathRoutesFound,
            turns,
            BuildDetails(result, startTurnNumber, alreadyLost, unmirrored, compensated, unexpectedReplan),
            hasRisk,
            BuildSearchLimitWarning(SearchBoundaryForDisplay(result)))
        {
            StatusContextText = statusContextText,
            PendingTurnSetup = pendingTurnSetup,
            IsPreliminary = result.IsPreliminary,
            BackendDisplay = InCombatSolverBackendState.CaptureCachedDisplaySnapshot(SolverSettings.Current.UseRustCombatKernel),
            RewardOutcomeText = RewardOutcome(result),
            UsedPotionOutcomeText = UsedPotionOutcome(result),
            PlannedPotionOutcomeText = PlannedPotionOutcome(result),
            StrategyOutcomes = SolverStrategyOutcomeText.Capture(result.Snapshot.RelicCounters,
                result.Snapshot.GrowthRewards, result.Snapshot.AllEnemiesDead),
            UnrecoveredLootText = DescribeUnrecoveredLoot(result.OutstandingStolenResource,
                result.Snapshot.UnrecoveredGold, result.Snapshot.UnrecoveredCards,
                result.ForfeitsEncounterGold),
        };
    }

    internal static string? DescribeUnrecoveredLoot(int outstanding, int? gold, int? cards, bool forfeitsGold)
    {
        string? stolen = outstanding <= 0 ? null
            : gold is { } g && cards is { } c
                ? SolverText.Format($"预计未追回：{c} 张牌 / {g} 金币")
                : SolverText.Format($"路线结束时未追回 {outstanding}");
        if (!forfeitsGold)
            return stolen;
        string reward = SolverText.Get("预计战后金币奖励减少");
        return stolen == null ? reward : stolen + "\n" + reward;
    }

    private static string? RewardOutcome(SolverResult result)
    {
        PotionRewardOutlook outlook = result.PotionRewardOutlook;
        if (!outlook.Enabled || result.CombatEndedTurn == null
            || !result.Snapshot.AllEnemiesDead || result.Snapshot.PlayerDead)
            return null;
        return RewardOutcome(outlook);
    }

    internal static string? RewardOutcome(PotionRewardOutlook outlook)
    {
        if (!outlook.Enabled)
            return null;
        return outlook.Forecast switch
        {
            PotionRewardForecast.Drop => SolverText.Format($"预计掉落：{SolverUiModelNames.Potion(outlook.ForecastPotionId!, outlook.ForecastPotionId!)}"),
            PotionRewardForecast.NoDrop => SolverText.Get("预计不掉落药水"),
            PotionRewardForecast.NoRewards => SolverText.Get("本场无战后奖励"),
            PotionRewardForecast.Unknown => SolverText.Get("战后掉药未知"),
            _ => throw new ArgumentOutOfRangeException(nameof(outlook.Forecast)),
        };
    }

    internal static string? UsedPotionOutcome(BattleDamageSnapshot battleDamage)
        => UsedPotionOutcome(battleDamage.PotionsUsedSoFar, battleDamage.PotionIdsUsedSoFar);

    private static string? UsedPotionOutcome(SolverResult result)
        => UsedPotionOutcome(result.BattlePotionsUsedSoFar, result.BattlePotionIdsUsedSoFar);

    private static string? UsedPotionOutcome(int potionsUsedSoFar, string[] potionIdsUsedSoFar)
    {
        if (potionsUsedSoFar == 0)
            return null;
        if (potionsUsedSoFar != potionIdsUsedSoFar.Length)
            throw new InvalidOperationException("已用药水数量与身份不一致。");
        string names = string.Join("、", potionIdsUsedSoFar.Select(id => SolverUiModelNames.Potion(id, id)));
        return SolverText.Format($"已用药：{potionsUsedSoFar}瓶（{names}）");
    }

    private static string? PlannedPotionOutcome(SolverResult result)
    {
        string[] ids = result.PlannedPotionIds;
        if (ids.Length != result.PotionCount)
            throw new InvalidOperationException("路线用药数量与药水身份不一致。");
        return PlannedPotionOutcome(ids, result.BattlePotionsUsedSoFar, speculativeUnwon: false);
    }

    private static string? PlannedPotionOutcome(string[] ids, int battlePotionsUsedSoFar, bool speculativeUnwon)
    {
        if (ids.Length == 0)
            return null;
        string names = string.Join("、", ids.Select(id => SolverUiModelNames.Potion(id, id)));
        if (speculativeUnwon)
            return SolverText.Format($"拟用药：{ids.Length}瓶（{names}）");
        return battlePotionsUsedSoFar == 0
            ? SolverText.Format($"预计用药：{ids.Length}瓶（{names}）")
            : SolverText.Format($"还要用：{ids.Length}瓶（{names}）");
    }

    private static SolverOverlayTurnSnapshot CaptureTurn(SolverResult result, int turn)
    {
        IEnumerable<PlanCardChoice> initialSetupChoices = turn == result.StartTurnNumber && !result.WasReused
            ? result.TurnSetupChoices
            : [];
        IEnumerable<PlanCardChoice> continuedTurnChoices = result.BestNode.Actions
            .FirstOrDefault(action => action.Turn == turn - 1 && action.TurnStartChoices is { Count: > 0 })
            ?.TurnStartChoices
            ?? [];
        IReadOnlyList<string> turnStartChoices = FormatTurnStartChoices(
            initialSetupChoices.Concat(continuedTurnChoices));
        SolverOverlayActionSnapshot[] actions = result.BestNode.Actions
            .Select((action, actionIndex) => (Action: action, Index: actionIndex))
            .Where(item => item.Action.Turn == turn && item.Action.IsExecutable)
            .Select(item =>
            {
                result.KillsAfterAction.TryGetValue(item.Index, out IReadOnlyList<string>? kills);
                return CaptureAction(item.Action, kills ?? []);
            })
            .ToArray();
        int endTurnIndex = -1;
        for (int index = result.BestNode.Actions.Count - 1; index >= 0; index--)
        {
            if (result.BestNode.Actions[index].Turn == turn
                && result.BestNode.Actions[index].Kind == PlanActionKind.EndTurn)
            {
                endTurnIndex = index;
                break;
            }
        }
        PlanAction? endTurn = endTurnIndex >= 0
            ? result.BestNode.Actions[endTurnIndex]
            : null;
        IReadOnlyList<string> endTurnKills = endTurnIndex >= 0
            && result.KillsAfterAction.TryGetValue(endTurnIndex, out IReadOnlyList<string>? recordedKills)
                ? recordedKills
                : [];
        int? enemyHpLost = result.EnemyHpLostByTurn.TryGetValue(turn, out int materializedEnemyHpLost)
            ? materializedEnemyHpLost
            : null;
        return new SolverOverlayTurnSnapshot(
            turn,
            turnStartChoices,
            actions,
            endTurn == null ? null : CaptureAction(endTurn, endTurnKills, actions.Length == 0),
            enemyHpLost,
            result.HpLostByTurn.GetValueOrDefault(turn),
            result.HpRecoveredByTurn.GetValueOrDefault(turn),
            result.EnergyLeftByTurn.GetValueOrDefault(turn),
            result.CombatEndedTurn == turn);
    }

    internal static SolverOverlayActionSnapshot CaptureAction(
        PlanAction action,
        IReadOnlyList<string> kills,
        bool isDirectEndTurn = false)
    {
        SolverOverlayActionSnapshot snapshot = new(
            action.ActionTitle,
            action.TargetName,
            null,
            [],
            kills.ToArray(),
            "",
            ResolveVisualKind(action),
            action.ReplayCount,
            new SolverActionTextIdentity(
                action.CardId, action.CardUpgradeLevel, action.PotionId,
                action.Kind == PlanActionKind.EndTurn, isDirectEndTurn,
                action.GetActionChoicesInExecutionOrder().Select(choice =>
                    (IReadOnlyList<SolverCardTextIdentity>)choice.Cards.Select(card =>
                        new SolverCardTextIdentity(card.CardId, card.UpgradeLevel, card.Title)).ToArray()).ToArray(),
                action.RelicEffects?.Select(effect => new SolverRelicTextIdentity(effect.RelicId, effect.RelicTitle, effect.Summary)).ToArray() ?? [])
                { CardEnchantmentId = action.CardEnchantmentId })
        {
            // Physical hand occurrence is deployment metadata, not visible action
            // identity. Stable combat IDs remain mandatory grouping boundaries.
            CycleIdentity = PlanActionKeyHelper.BuildCycleActionKey(action with
            {
                CardOccurrence = 0,
                TargetIndex = action.TargetCombatId.HasValue ? -1 : action.TargetIndex,
            }),
        };
        return SolverActionTextIdentity.Refresh(snapshot);
    }

    // ModelDb.AllCards 是惰性 LINQ 查询，每次枚举都重跑 SelectMany/Distinct 并分配整套 HashSet；
    // 进度刷新会对路线里每个动作各查一次。按牌 Id 建一次只读索引即可（ModelDb 在 Init 后不变）。
    private static Dictionary<string, SolverOverlayActionVisualKind>? _visualKindsByCardId;

    private static SolverOverlayActionVisualKind ResolveVisualKind(PlanAction action)
    {
        if (action.Kind == PlanActionKind.UsePotion)
            return SolverOverlayActionVisualKind.Potion;
        Dictionary<string, SolverOverlayActionVisualKind> index =
            _visualKindsByCardId ??= BuildVisualKindIndex();
        return action.CardId is { } cardId && index.TryGetValue(cardId, out SolverOverlayActionVisualKind kind)
            ? kind
            : SolverOverlayActionVisualKind.Other;
    }

    private static Dictionary<string, SolverOverlayActionVisualKind> BuildVisualKindIndex()
    {
        Dictionary<string, SolverOverlayActionVisualKind> index = new(StringComparer.Ordinal);
        foreach (CardModel card in ModelDb.AllCards)
        {
            // 与原实现 FirstOrDefault 一致：同名 Id 只保留首个匹配。
            index.TryAdd(card.Id.Entry, card.Type.ToString() switch
            {
                "Attack" => SolverOverlayActionVisualKind.Attack,
                "Skill" => SolverOverlayActionVisualKind.Skill,
                "Power" => SolverOverlayActionVisualKind.Power,
                "Curse" or "Status" => SolverOverlayActionVisualKind.Negative,
                _ => SolverOverlayActionVisualKind.Other,
            });
        }
        return index;
    }

    private static IReadOnlyList<string> FormatTurnStartChoices(IEnumerable<PlanCardChoice> choices)
        => choices.Where(choice => choice.Effect != PlanChoiceEffect.ApplyKnowledgeCurse || choice.Timing != PlanChoiceTiming.EnemyTurn)
            .Select(FormatTurnStartChoice)
            .ToArray();

    private static readonly Dictionary<string, string> ChoiceSourceTitles = new(StringComparer.Ordinal);
    private static string _choiceSourceTitlesLanguage = string.Empty;

    private static string ResolveChoiceSourceTitle(string sourceId)
    {
        string language = LocManager.Instance.Language;
        if (_choiceSourceTitlesLanguage != language)
        {
            ChoiceSourceTitles.Clear();
            _choiceSourceTitlesLanguage = language;
        }

        if (ChoiceSourceTitles.TryGetValue(sourceId, out string? cached))
            return cached;

        string title = sourceId switch
        {
            "TOOLS_OF_THE_TRADE_POWER" => ModelDb.Power<ToolsOfTheTradePower>().Title.GetFormattedText(),
            "TYRANNY_POWER" => ModelDb.Power<TyrannyPower>().Title.GetFormattedText(),
            "ENTROPY_POWER" => ModelDb.Power<EntropyPower>().Title.GetFormattedText(),
            "STRATAGEM_POWER" => ModelDb.Power<StratagemPower>().Title.GetFormattedText(),
            "FOREGONE_CONCLUSION_POWER" => ModelDb.Power<ForegoneConclusionPower>().Title.GetFormattedText(),
            "MAYHEM_POWER" => ModelDb.Power<MayhemPower>().Title.GetFormattedText(),
            "TOASTY_MITTENS" => ModelDb.Relic<ToastyMittens>().Title.GetFormattedText(),
            "CHOICES_PARADOX" => ModelDb.Relic<ChoicesParadox>().Title.GetFormattedText(),
            "TOOLBOX" => ModelDb.Relic<Toolbox>().Title.GetFormattedText(),
            "KNOWLEDGE_DEMON_DOMINION" => SolverText.Get("知识恶魔领域"),
            "GAMBLING_CHIP" => ModelDb.Relic<GamblingChip>().Title.GetFormattedText(),
            _ => ResolveDynamicChoiceSourceTitle(sourceId),
        };

        ChoiceSourceTitles[sourceId] = title;
        return title;
    }

    private static string ResolveDynamicChoiceSourceTitle(string sourceId)
    {
        RelicModel? relic = ModelDb.AllRelics.FirstOrDefault(r => r.Id.Entry == sourceId || r.GetType().Name == sourceId);
        if (relic != null)
            return relic.Title.GetFormattedText();

        PowerModel? power = ModelDb.AllPowers.FirstOrDefault(p => p.Id.Entry == sourceId || p.GetType().Name == sourceId);
        if (power != null)
            return power.Title.GetFormattedText();

        CardModel? card = ModelDb.AllCards.FirstOrDefault(c => c.Id.Entry == sourceId || c.GetType().Name == sourceId);
        if (card != null)
            return card.Title;

        return sourceId;
    }

    private static string FormatTurnStartChoice(PlanCardChoice choice)
    {
        string source = ResolveChoiceSourceTitle(choice.SourceId);
        string effect = choice.Effect switch
        {
            PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw => SolverText.Get("弃"),
            PlanChoiceEffect.Exhaust => SolverText.Get("耗尽"),
            PlanChoiceEffect.Transform => SolverText.Get("变换"),
            PlanChoiceEffect.MoveToHand or PlanChoiceEffect.MoveToHandFreeThisTurn => SolverText.Get("选择"),
            PlanChoiceEffect.GenerateToHand or PlanChoiceEffect.ModDefined or PlanChoiceEffect.ApplyKnowledgeCurse => SolverText.Get("选择"),
            PlanChoiceEffect.Upgrade => SolverText.Get("升级"),
            PlanChoiceEffect.Duplicate => SolverText.Get("复制"),
            _ => choice.Effect.ToString(),
        };
        string colon = SolverText.IsEnglish ? ": " : "：";
        string separator = SolverText.IsEnglish ? ", " : "、";
        string cards = string.Join(separator, choice.Cards.Select(card => SolverUiModelNames.Card(card.CardId, card.UpgradeLevel, card.Title)));
        return $"{source}{colon}{effect} {cards}";
    }

    private static string BuildDetails(
        SolverResult result,
        int displayedTurn,
        int alreadyLost,
        IReadOnlyList<string> unmirrored,
        IReadOnlyList<string> compensated,
        bool unexpectedReplan)
    {
        string searchDetails = result.WasRestoredFromCache
            ? SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]搜索[/color]  战斗状态一致，恢复已记录路线  │  本次 0 节点")
            : result.WasReused
            ? SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]搜索[/color]  跨回合状态一致，复用既有路线  │  本回合 0 节点")
            : SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]搜索[/color]  {result.RequestBudget?.ExpandedNodes ?? (result.TotalExpandedNodes > 0 ? result.TotalExpandedNodes : result.ExpandedNodes)} 节点  │  {result.TotalSearchElapsed.TotalMilliseconds:F0} ms");
        List<string> detailLines =
        [
            searchDetails,
            SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]运行[/color]  后台分配 {FormatMegabytes(result.TotalWorkerAllocatedBytes)} MB  │  GC {result.TotalGen0Collections}/{result.TotalGen1Collections}/{result.TotalGen2Collections}  │  暂停 {result.TotalGcPauseDuration.TotalMilliseconds:F1} ms  │  延迟探测 {result.StandPatProbes}"),
            SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]战损[/color]  本局已发生 {alreadyLost}  │  路线未来卖血 {result.FutureSoldHp}  │  本局累计卖血 {result.SoldHp}"),
            SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]药水[/color]  本局已喝 {result.BattlePotionsUsedSoFar} 瓶  │  路线还要用 {result.PotionCount} 瓶  │  预计省血 {result.PotionHpSaved}/{result.PotionHpRequired} HP  │  门槛淘汰 {result.PotionBranchesRejected}"),
            SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]防守[/color]  本回合最高可起防 {result.MaxBlockByTurn.GetValueOrDefault(displayedTurn)}  │  路线实际起防 {result.ActualBlockByTurn.GetValueOrDefault(displayedTurn)}  │  卖血 {result.SoldHpByTurn.GetValueOrDefault(displayedTurn)}"),
            SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]边界[/color]  {BoundaryText(SearchBoundaryForDisplay(result))}  │  停止洗牌分支 {result.ShuffleBranchesPruned}  │  不可避免战损 {result.UnavoidableHpLost}"),
        ];
        if (result.TheftPolicy is { } theftPolicy)
        {
            detailLines.Insert(
                3,
                SolverText.Format($"[color={SolverUiTokens.Palette.TextMutedHex}]偷窃策略[/color]  ") +
                $"{(theftPolicy == SolverTheftPolicy.PreserveResources ? SolverText.Get("保牌/保钱") : SolverText.Get("放走"))}  │  " +
                SolverText.Format($"路线结束时未追回 {result.OutstandingStolenResource}"));
        }
        if (unmirrored.Count > 0)
            detailLines.Add(SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}][b]未镜像[/b][/color]  {JoinCoverage(unmirrored)}"));
        if (compensated.Count > 0)
            detailLines.Add(SolverText.Format($"[color={SolverUiTokens.Palette.SuccessHex}][b]求解器已补偿[/b][/color]  {JoinCoverage(compensated)}"));
        if (result.Forecast.ApproximationDetails.Count > 0)
        {
            detailLines.Add(
                SolverText.Format($"[color={SolverUiTokens.Palette.WarningHex}][b]近似预测[/b][/color]  ") +
                JoinCoverage(result.Forecast.ApproximationDetails));
        }
        if (result.ProjectedBattleHpLossIncrease > 0)
        {
            detailLines.Add(
                SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}][b]路线失配[/b][/color]  ") +
                SolverText.Format($"完整路线原预计 {result.PreviousProjectedBattleHpLost} HP，重算后 {result.ProjectedBattleHpLost} HP，") +
                SolverText.Format($"增加 {result.ProjectedBattleHpLossIncrease} HP。") +
                (SolverController.AllowsPlayerUploadGuidance ? SolverUiTokens.BugReportUploadInstruction : string.Empty));
        }
        if (unexpectedReplan)
        {
            detailLines.Add(
                SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}][b]计划外重算[/b][/color]  ") +
                SolverText.Get("求解器执行后的预测状态与实机不一致。") +
                (SolverController.AllowsPlayerUploadGuidance ? SolverUiTokens.BugReportUploadInstruction : string.Empty));
        }
        return string.Join('\n', detailLines);
    }

    private static string ConfidenceText(SolverResult result)
    {
        if (result.Forecast.HasUnsupportedIntent
            || result.Snapshot.PredictionGaps.Any(gap => !gap.Compensated))
        {
            return SolverText.Get("低可信度");
        }
        return result.Forecast.IsExactForModeledDamage ? SolverText.Get("高可信度") : SolverText.Get("中等可信度");
    }

    internal static SearchBoundaryReason SearchBoundaryForDisplay(SolverResult result)
    {
        if (result.BoundaryReason is SearchBoundaryReason.None or SearchBoundaryReason.NodeLimit or SearchBoundaryReason.TimeLimit)
        {
            // Reuse and cache restoration perform no new search and have no request budget.
            if (result.WasReused || result.WasRestoredFromCache)
                return SearchBoundaryReason.None;
            return result.RequestBudget?.LimitReason ?? result.BoundaryReason;
        }
        return result.BoundaryReason;
    }

    internal static string? BuildSearchLimitWarning(SearchBoundaryReason reason) => null;

    private static string BoundaryText(SearchBoundaryReason reason) => reason switch
    {
        SearchBoundaryReason.Shuffle => SolverText.Get("下次洗牌"),
        SearchBoundaryReason.NoCards => SolverText.Get("无牌可抽"),
        SearchBoundaryReason.UnsupportedEffect => SolverText.Get("未镜像死亡效果"),
        SearchBoundaryReason.DynamicResolution => SolverText.Get("真实结算后重搜"),
        SearchBoundaryReason.PendingChoice => SolverText.Get("展开选牌"),
        SearchBoundaryReason.EventDefeat => SolverText.Get("事件挑战失败"),
        SearchBoundaryReason.NodeLimit => SolverText.Get("节点上限"),
        SearchBoundaryReason.TurnLimit => SolverText.Get("回合上限"),
        SearchBoundaryReason.TimeLimit => SolverText.Get("时间预算"),
        _ => SolverText.Get("搜索完成"),
    };

    private static string JoinCoverage(IReadOnlyList<string> entries)
    {
        const int maxVisible = 3;
        string text = string.Join("、", entries.Take(maxVisible));
        return entries.Count > maxVisible ? SolverText.Format($"{text} 等 {entries.Count} 项（完整列表见日志）") : text;
    }

    private static string FormatMegabytes(long bytes)
        => (bytes / (1024d * 1024d)).ToString("F1");
}
