namespace CombatSolver;

internal enum SearchPhaseKind
{
    None = 0,
    BaselineNoPotion = 1,
    BaselineRoute = 2,
    EvaluatingPotions = 3,
    OptimizingPotions = 4,
    SeekingSurvival = 5,
    DeepeningStrategy = 6,
    ExploringAltOpenings = 7,
    RefiningEndgame = 8,
    WideDeepening = 9,
}

internal enum SearchTakeoverKind
{
    ApplyCurrentTurn,
    AdoptRoute,
}

internal sealed record SearchTakeoverRequest(
    SearchTakeoverKind Kind,
    SolverRouteAdoptionSeed? RouteAdoptionSeed = null,
    bool StopAfterResult = false);

internal sealed class SolverRouteAdoptionSeed(
    int candidateVersion,
    IReadOnlyList<PlanAction> actions,
    Func<SolverResult> materialize)
{
    private readonly Lazy<SolverResult> _materialized = new(
        materialize,
        LazyThreadSafetyMode.ExecutionAndPublication);

    public int CandidateVersion { get; } = candidateVersion;
    public IReadOnlyList<PlanAction> Actions { get; } = actions;

    public SolverResult Materialize()
        => _materialized.Value;
}

internal sealed class SearchInteractionState
{
    private readonly object _gate = new();
    private int _acceptingTakeover = 1;
    private SearchTakeoverRequest? _takeoverRequest;

    public SearchProgressDisplayState ProgressDisplay { get; } = new();
    public SolverProgress? Progress;
    public SolverProgress? RenderedProgress { get; private set; }
    public SolverRouteAdoptionSeed? RenderedRouteAdoptionSeed { get; set; }
    public SolverResult? StoppedResult { get; private set; }
    public LiveCombatStamp? StoppedStamp { get; private set; }
    public long? StoppedRootInputSequence { get; private set; }

    public SearchTakeoverRequest? CurrentTakeoverRequest
        => Volatile.Read(ref _takeoverRequest);
    public bool CanAcceptTakeover
        => Volatile.Read(ref _acceptingTakeover) != 0;
    public bool IsApplyingCurrentTurn
        => CurrentTakeoverRequest?.Kind == SearchTakeoverKind.ApplyCurrentTurn;
    public bool IsAdoptingRoute
        => CurrentTakeoverRequest?.Kind == SearchTakeoverKind.AdoptRoute;
    public bool StopRequested
        => CurrentTakeoverRequest?.StopAfterResult == true;

    public void PublishProgress(SolverProgress progress)
        => Volatile.Write(ref Progress, progress);

    public bool TryCreateDisplayProgress(long now, out SolverProgress displayProgress)
    {
        SolverProgress? progress = Volatile.Read(ref Progress);
        if (progress == null || ReferenceEquals(progress, RenderedProgress)
            || !ProgressDisplay.TryCreate(progress, now, out displayProgress))
        {
            displayProgress = null!;
            return false;
        }
        RenderedProgress = displayProgress;
        return true;
    }

    public void ResetForSearch()
    {
        lock (_gate)
        {
            Volatile.Write(ref _takeoverRequest, null);
            Volatile.Write(ref _acceptingTakeover, 1);
        }
        Progress = null;
        RenderedProgress = null;
        RenderedRouteAdoptionSeed = null;
        StoppedResult = null;
        StoppedStamp = null;
        StoppedRootInputSequence = null;
        ProgressDisplay.Restart(Environment.TickCount64);
    }

    public bool RequestApplyCurrentTurn()
        => RequestTakeover(new SearchTakeoverRequest(SearchTakeoverKind.ApplyCurrentTurn));

    public bool RequestAdoptRoute(SolverRouteAdoptionSeed seed, bool stopAfterResult = false)
        => RequestTakeover(new SearchTakeoverRequest(
            SearchTakeoverKind.AdoptRoute,
            seed,
            stopAfterResult));

    private bool RequestTakeover(SearchTakeoverRequest request)
    {
        lock (_gate)
        {
            if (!CanAcceptTakeover || _takeoverRequest != null)
                return false;
            Volatile.Write(ref _takeoverRequest, request);
            return true;
        }
    }

    public SolverResult FinalizeWorkerResult(SolverResult result)
    {
        lock (_gate)
        {
            Volatile.Write(ref _acceptingTakeover, 0);
            SearchTakeoverRequest? request = CurrentTakeoverRequest;
            if (request?.Kind == SearchTakeoverKind.AdoptRoute
                && request.RouteAdoptionSeed != null
                && result.ResultScope != SolverResultScope.RouteAdoption)
            {
                return request.RouteAdoptionSeed.Materialize();
            }
            return result;
        }
    }

    public void PreserveStoppedResult(
        SolverResult result,
        LiveCombatStamp stamp,
        long? rootInputSequence = null)
    {
        StoppedResult = result;
        StoppedStamp = stamp;
        StoppedRootInputSequence = rootInputSequence;
    }

    public SolverResult? TakeStoppedResult(LiveCombatStamp currentStamp)
    {
        SolverResult? result = StoppedStamp == currentStamp ? StoppedResult : null;
        StoppedResult = null;
        StoppedStamp = null;
        StoppedRootInputSequence = null;
        return result;
    }

    // Worker completion and UI takeover completion are separate boundaries. Setup keeps its
    // native choice session alive after a result, so it must retire the request explicitly.
    public SearchTakeoverRequest? CompleteTakeover()
    {
        lock (_gate)
        {
            SearchTakeoverRequest? completed = _takeoverRequest;
            Volatile.Write(ref _takeoverRequest, null);
            Volatile.Write(ref _acceptingTakeover, 0);
            RenderedRouteAdoptionSeed = null;
            return completed;
        }
    }
}

internal sealed record SolverInterimResult(
    bool Won,
    int OutstandingStolenResource,
    int ProjectedBattleHpLost,
    int StrategicHpDeficit,
    int PotionStrategicCost,
    int ProjectedBattlePotionCount,
    int EnemyHp,
    double Score,
    int? CombatEndedTurn = null)
{
    public SolverTheftPolicy? TheftPolicy { get; init; }
    public bool ForfeitsEncounterGold { get; init; }
    public bool Survives { get; init; }
    public int DeathSaveUseCount { get; init; }
    public int GrowthHpCredit { get; init; }
    public int GrowthRewardCount { get; init; }
    public int OptionalPaidPotionCount { get; init; }
    public int PlayerHp { get; init; }
    public int EndPlayerMaxHp { get; init; }
    public int RouteTurn { get; init; }
    public bool OnlyDeathRoutesFound { get; init; }
}

internal sealed record SolverFrontierTurn(
    int Turn,
    IReadOnlyList<PlanAction> Actions,
    int HpLost,
    int HpRecovered,
    int EnemyHpLost,
    int EnergyLeft,
    bool CombatEnded)
{
    public IReadOnlyList<PlanCardChoice> TurnStartChoices { get; init; } = [];

    public static IReadOnlyList<PlanCardChoice> ChoicesForTurn(
        int turn,
        int startTurn,
        IReadOnlyList<PlanCardChoice> setupChoices,
        IReadOnlyList<PlanAction> actions)
    {
        IReadOnlyList<PlanCardChoice> preceding = actions
            .FirstOrDefault(action => action.Turn == turn - 1 && action.TurnStartChoices is { Count: > 0 })
            ?.TurnStartChoices ?? [];
        return turn == startTurn
            ? setupChoices.Concat(preceding).ToArray()
            : preceding;
    }

    public static IReadOnlyList<SolverFrontierTurn> FromResult(SolverResult result)
        => result.BestNode.Actions
            .GroupBy(action => action.Turn)
            .OrderBy(group => group.Key)
            .Select(group => new SolverFrontierTurn(
                group.Key,
                group.ToArray(),
                result.HpLostByTurn.GetValueOrDefault(group.Key),
                result.HpRecoveredByTurn.GetValueOrDefault(group.Key),
                result.EnemyHpLostByTurn.GetValueOrDefault(group.Key),
                result.EnergyLeftByTurn.GetValueOrDefault(group.Key),
                result.CombatEndedTurn == group.Key)
            {
                TurnStartChoices = ChoicesForTurn(
                    group.Key,
                    result.StartTurnNumber,
                    result.WasReused ? [] : result.TurnSetupChoices,
                    result.BestNode.Actions),
            })
            .ToArray();
}

internal sealed record SolverCurrentTurnPreview(
    int CandidateVersion,
    int Turn,
    IReadOnlyList<PlanAction> Actions,
    int HpLost,
    int HpRecovered,
    int EnemyHpLost,
    int EnergyLeft,
    bool CombatEnded,
    IReadOnlyList<SolverFrontierTurn>? FrontierTurns = null)
{
    public IReadOnlyList<PlanCardChoice> TurnStartChoices { get; init; } = [];

    public static SolverCurrentTurnPreview FromResult(
        SolverResult result,
        int candidateVersion = 0)
        => new(
            candidateVersion,
            result.StartTurnNumber,
            result.BestNode.Actions
                .Where(action => action.Turn == result.StartTurnNumber)
                .ToArray(),
            result.HpLostByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.HpRecoveredByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.EnemyHpLostByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.EnergyLeftByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.CombatEndedTurn == result.StartTurnNumber,
            SolverFrontierTurn.FromResult(result))
        {
            TurnStartChoices = result.WasReused ? [] : result.TurnSetupChoices,
        };
}

internal sealed record SolverSpeculativeRoutePreview(
    int CandidateVersion,
    int StartTurnNumber,
    int ProjectedBattlePotionCount,
    int ProjectedBattleHpLost,
    bool CombatEnded,
    bool OnlyDeathRoutesFound,
    bool HasRisk,
    IReadOnlyList<SolverFrontierTurn> Turns)
{
    public bool Won { get; init; }
    public bool Survives { get; init; } = true;
    public int? CombatEndedTurn { get; init; }
    public int BattleHpLostSoFar { get; init; }
    public int BattlePotionsUsedSoFar { get; init; }
    public string[] BattlePotionIdsUsedSoFar { get; init; } = [];
    public string[] PlannedPotionIds { get; init; } = [];
    public int RouteHpRecovered { get; init; }
    public int RoutePostCombatRelicHeal { get; init; }
    public int OutstandingStolenResource { get; init; }
    public int? UnrecoveredGold { get; init; }
    public int? UnrecoveredCards { get; init; }
    public bool ForfeitsEncounterGold { get; init; }
    public PotionRewardOutlook PotionRewardOutlook { get; init; }
    public RelicCounterEvaluation RelicCounters { get; init; }
    public GrowthValues GrowthRewards { get; init; }
    public bool AllEnemiesDead { get; init; }

    public static SolverSpeculativeRoutePreview FromResult(
        SolverResult result,
        int candidateVersion = 0)
    {
        bool won = result.CombatEndedTurn.HasValue
            && result.Snapshot.AllEnemiesDead
            && !result.Snapshot.PlayerDead;
        bool survives = !result.Snapshot.PlayerDead;
        int routeHpRecovered = result.BattleHpRecoveredOrGainedSoFar
            + result.HpRecoveredByTurn
                .Where(item => item.Key >= result.StartTurnNumber)
                .Sum(item => item.Value);
        return new(
            candidateVersion,
            result.StartTurnNumber,
            result.ProjectedBattlePotionCount,
            result.ProjectedBattleHpLost,
            result.CombatEndedTurn.HasValue,
            result.OnlyDeathRoutesFound,
            result.Snapshot.HasRisk,
            SolverFrontierTurn.FromResult(result))
        {
            Won = won,
            Survives = survives,
            CombatEndedTurn = result.CombatEndedTurn,
            BattleHpLostSoFar = result.BattleHpLostSoFar,
            BattlePotionsUsedSoFar = result.BattlePotionsUsedSoFar,
            BattlePotionIdsUsedSoFar = result.BattlePotionIdsUsedSoFar,
            PlannedPotionIds = result.PlannedPotionIds,
            RouteHpRecovered = routeHpRecovered,
            RoutePostCombatRelicHeal = result.PostCombatRelicHeal,
            OutstandingStolenResource = result.OutstandingStolenResource,
            UnrecoveredGold = result.Snapshot.UnrecoveredGold,
            UnrecoveredCards = result.Snapshot.UnrecoveredCards,
            ForfeitsEncounterGold = result.ForfeitsEncounterGold,
            PotionRewardOutlook = result.PotionRewardOutlook,
            RelicCounters = result.Snapshot.RelicCounters,
            GrowthRewards = result.Snapshot.GrowthRewards,
            AllEnemiesDead = result.Snapshot.AllEnemiesDead,
        };
    }
}

internal sealed record SolverProgress(
    int StartTurnNumber,
    int CurrentTurnNumber,
    int CompletedTurnLayers,
    int PlayDepth,
    int ExpandedNodes,
    long ReviewedWorldlines,
    int MaxNodes,
    int FrontierNodes,
    int EndedNodes,
    long ElapsedMilliseconds,
    string Phase,
    SolverInterimResult? CurrentBestResult = null,
    SolverCurrentTurnPreview? CurrentTurnPreview = null,
    SolverSpeculativeRoutePreview? SpeculativeRoutePreview = null,
    SolverRouteAdoptionSeed? RouteAdoptionSeed = null,
    int RequestBudgetMilliseconds = 0,
    SearchPhaseKind PhaseKind = SearchPhaseKind.None,
    int PhaseFocusTurn = 0)
{
    public int PassIndex { get; init; }
    public long BaseBudgetMilliseconds { get; init; }
    public long MaxExtendedBudgetMilliseconds { get; init; }
    public long EffectiveBudgetMilliseconds { get; init; }
    public bool IsExtended { get; init; }
    public int EffectiveDop { get; init; }
    public long TranspositionPrunes { get; init; }
    public int ActiveTranspositionEntries { get; init; }
}
