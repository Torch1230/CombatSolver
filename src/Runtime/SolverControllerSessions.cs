using System.Globalization;
using CombatSolver.Api;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed record CompleteProjectionBaseline(
    int StartTurnNumber,
    int ProjectedBattleHpLost,
    string StateDifference);

internal sealed class SearchProgressDisplayState(long startedAtTick)
{
    public SearchProgressDisplayState() : this(Environment.TickCount64)
    {
    }

    public long StartedAtTick { get; private set; } = startedAtTick;
    public long LastRenderAtTick { get; private set; } = startedAtTick;
    public SolverProgress? RenderedProgress { get; private set; }

    public void Restart(long nowTick)
    {
        StartedAtTick = nowTick;
        LastRenderAtTick = nowTick;
        RenderedProgress = null;
    }

    public bool TryCreate(
        SolverProgress? progress,
        long nowTick,
        out SolverProgress displayProgress)
    {
        if (progress == null)
        {
            displayProgress = null!;
            return false;
        }
        bool isFirstProgress = RenderedProgress == null;
        bool isFirstCandidate = RenderedProgress?.SpeculativeRoutePreview == null
            && progress.SpeculativeRoutePreview != null;
        bool isFirstVictory = RenderedProgress?.SpeculativeRoutePreview?.Won != true
            && progress.SpeculativeRoutePreview?.Won == true;
        if (!isFirstProgress && !isFirstCandidate && !isFirstVictory
            && nowTick - LastRenderAtTick < HotSearchConstants.ProgressUiIntervalMilliseconds)
        {
            displayProgress = null!;
            return false;
        }

        long elapsedMilliseconds = Math.Max(
            progress.ElapsedMilliseconds,
            Math.Max(
                RenderedProgress?.ElapsedMilliseconds ?? 0L,
                Math.Max(0L, nowTick - StartedAtTick)));
        displayProgress = elapsedMilliseconds == progress.ElapsedMilliseconds
            ? progress
            : progress with { ElapsedMilliseconds = elapsedMilliseconds };
        LastRenderAtTick = nowTick;
        RenderedProgress = displayProgress;
        return true;
    }
}

internal sealed class SolverCombatSession
{
    public SolverCombatSession() => Worldline = new WorldlineAnchorTracker(UploadPolicy);

    public CombatState? State { get; set; }
    public SolverResult? LatestResult { get; set; }
    public LiveCombatStamp? LatestStamp { get; set; }
    public SolverResult? ContinuationSource { get; set; }
    public ReplanDivergenceTracker Divergence { get; } = new();
    public SearchInteractionState? StoppedSearch { get; set; }
    public bool FullAutoEnabled { get; set; }
    public bool RouteFrozen { get; set; }
    public int? RetainedRouteCheckedTurn { get; set; }
    public long NextRetainedValidityCheckAt { get; set; }
    public bool? RetainedRouteWasCurrent { get; set; }
    public SolverTheftPolicy? TheftPolicy { get; set; }
    public CompleteProjectionBaseline? PendingCompleteProjectionBaseline { get; set; }
    public bool AutomaticSearchPaused { get; set; }
    public int? AutomaticSearchPausedTurn { get; set; }
    public bool ManualSearchAfterTurnSetupRequested { get; set; }
    public int? DeployAfterTurnSetupTurn { get; set; }
    public CombatState? TurnSetupResumeState { get; set; }
    public Dictionary<ReplanCause, int> ReplanCounts { get; } = [];
    public HashSet<SolverResult> ReviewedWorldlineResults { get; } = [];
    public int SearchesStarted { get; set; }
    public long ReviewedWorldlinesTotal { get; set; }
    public int ContinuationsReused { get; set; }
    public int RoutesRestored { get; set; }
    public IReadOnlyList<string> LastContinuationDifferences { get; set; } = [];
    public int? LastSolverDeployedTurn { get; set; }
    public bool ManualControlObserved { get; set; }
    public bool CombatWonObserved { get; set; }
    public bool ShowcaseMode { get; set; }
    public CombatBugReportIssueLedger BugReportIssues { get; } = new();
    public CombatBugReportUploadPolicy UploadPolicy { get; } = new();
    public WorldlineAnchorTracker Worldline { get; }
}

internal sealed record WorldlineSearchInput(
    CombatRootSnapshot Root, BattleDamageSnapshot Damage, SearchPolicySnapshot Policy,
    SolverSettingsSnapshot Settings, PotionModel?[] Bottles, bool HasPriorExplicitPotion)
{
    public static WorldlineSearchInput Capture(CombatRootSnapshot root, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, SolverSettingsSnapshot settings)
        => new(root, damage, policy, settings, root.PlayerIdentity.PotionSlots.ToArray(),
            policy.PotionPolicy == SolverPotionPolicy.RequireAtLeastOne
                && CombatBugReportExporter.HasRecordedExplicitPotionUse());
}

internal sealed class SolverSearchSession(
    int generation,
    CombatState state,
    LiveCombatStamp stamp,
    bool deployWhenReady)
{
    private static readonly double[] FrameBucketUpperBounds =
        [16.7d, 25d, 33d, 50d, 100d, double.MaxValue];
    private readonly int[] _frameBuckets = new int[FrameBucketUpperBounds.Length];

    public int Generation { get; } = generation;
    public int StartTurnNumber { get; init; }
    public PotionRewardOutlook PotionRewardOutlook { get; set; }
    public ReplanCause ReplanCause { get; init; }
    public long RootCaptureInputSequence { get; init; }
    public WorldlineSearchInput? WorldlineInput { get; set; }
    public bool CompletedCSharpSearch { get; set; }
    public CombatState State { get; } = state;
    public LiveCombatStamp Stamp { get; } = stamp;
    public CancellationTokenSource Cancellation { get; } = new();
    public Task WorkerCompletion { get; set; } = Task.CompletedTask;
    public TaskCompletionSource CallbackCompletion { get; } = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    public bool CallbackScheduled { get; set; }
    public int ReferenceReleaseState;
    public int CancellationDisposeState;
    private int _stoppedByUser;
    private int _rustKernelActive;
    public bool StoppedByUser => Volatile.Read(ref _stoppedByUser) != 0;
    public bool IsRustKernelActive => Volatile.Read(ref _rustKernelActive) != 0;
    public void MarkStoppedByUser() => Interlocked.Exchange(ref _stoppedByUser, 1);
    public void SetRustKernelActive(bool active) => Interlocked.Exchange(ref _rustKernelActive, active ? 1 : 0);
    public bool DeployWhenReady { get; set; } = deployWhenReady;
    public SolverResult? PreliminaryResult { get; set; }
    public bool PlayerInputObserved { get; private set; }
    public void ObserveInput(string origin)
    {
        if (origin == "player") PlayerInputObserved = true;
    }
    public int MaxDegreeOfParallelism { get; set; } = 1;
    public LiveSearchProgressTracker? LiveProgress { get; set; }
    public SearchInteractionState Interaction { get; } = new();
    public int FrameCount { get; private set; }
    public int FramesOver33Milliseconds { get; private set; }
    public int FramesOver50Milliseconds { get; private set; }
    public int FramesOver100Milliseconds { get; private set; }
    public double MaxFrameGapMilliseconds { get; private set; }

    public long ProcessAllocatedBytesAtStart { get; } = GC.GetTotalAllocatedBytes(precise: false);
    public TimeSpan ProcessGcPauseAtStart { get; } = GC.GetTotalPauseDuration();

    public void ObserveFrame(double milliseconds)
    {
        FrameCount++;
        if (milliseconds > MaxFrameGapMilliseconds)
            MaxFrameGapMilliseconds = milliseconds;
        if (milliseconds >= 33d)
            FramesOver33Milliseconds++;
        if (milliseconds >= 50d)
            FramesOver50Milliseconds++;
        if (milliseconds >= 100d)
            FramesOver100Milliseconds++;
        for (int index = 0; index < FrameBucketUpperBounds.Length; index++)
        {
            if (milliseconds > FrameBucketUpperBounds[index])
                continue;
            _frameBuckets[index]++;
            break;
        }
    }

    public double FramePercentile(double percentile)
    {
        if (FrameCount == 0)
            return 0d;
        int rank = Math.Max(1, (int)Math.Ceiling(FrameCount * percentile));
        int cumulative = 0;
        for (int index = 0; index < _frameBuckets.Length; index++)
        {
            cumulative += _frameBuckets[index];
            if (cumulative >= rank)
            {
                return index == FrameBucketUpperBounds.Length - 1
                    ? MaxFrameGapMilliseconds
                    : FrameBucketUpperBounds[index];
            }
        }
        return MaxFrameGapMilliseconds;
    }
}

internal sealed class SolverDeploymentSession
{
    public CombatState? State { get; init; }
    public int StartTurnNumber { get; init; }
    public CancellationTokenSource Cancellation { get; } = new();
    public Task Operation { get; set; } = Task.CompletedTask;
    public int ReferenceReleaseState;
    public int CancellationDisposeState;
}

/// <summary>
/// Per-search thread-safe live telemetry projector. All localized encounter/potion names are
/// frozen once on the main thread before worker launch; worker-thread ticks only read immutable
/// dictionaries and pre-materialized <see cref="PlanAction"/> titles.
/// </summary>
internal sealed class LiveSearchProgressTracker(
    long searchId,
    string encounterId,
    string encounterTitleZh,
    string roomType,
    int turnNumber,
    long baseBudgetMs,
    long extendedBudgetMs,
    bool earlyStopEligible,
    int configuredDop,
    long priorBattleReviewedWorldlines,
    int battleHpLostSoFar,
    int rootPlayerMaxHp,
    IReadOnlyDictionary<string, string> potionNamesZh)
{
    private const int MaxPreviewActions = 6;
    private readonly object _gate = new();
    private bool _closed;
    private long _sequence;
    private long _prevElapsedMs;
    private long _prevReviewed;
    private bool _hasEma;
    private double _emaSpeed;
    private long _cachedCandidateVersion = -1L;
    private IReadOnlyList<string> _cachedPotionIds = Array.Empty<string>();
    private IReadOnlyList<string> _cachedPotionNamesZh = Array.Empty<string>();
    private IReadOnlyList<string> _cachedPreviewActions = Array.Empty<string>();
    private LiveSearchProgressSnapshot? _lastSnapshot;

    public LiveSearchProgressSnapshot BuildStartSnapshot(long timestampUnixMs, out long sequence)
    {
        lock (_gate)
        {
            sequence = ++_sequence;
            LiveSearchProgressSnapshot snapshot = new(
                SearchId: searchId,
                State: "searching",
                EncounterId: encounterId,
                EncounterTitleZh: encounterTitleZh,
                RoomType: roomType,
                TurnNumber: turnNumber,
                PassIndex: 0,
                PhaseKind: (int)SearchPhaseKind.None,
                PhaseTextZh: FormatPhaseTextZh(SearchPhaseKind.None, 0),
                ElapsedMs: 0L,
                BaseBudgetMs: baseBudgetMs,
                ExtendedBudgetMs: extendedBudgetMs,
                EffectiveBudgetMs: baseBudgetMs,
                IsExtended: false,
                EarlyStopEligible: earlyStopEligible,
                EarlyStopTriggered: false,
                SearchDop: configuredDop,
                ExpandedNodes: 0L,
                ReviewedWorldlines: 0L,
                BattleReviewedWorldlinesTotal: priorBattleReviewedWorldlines,
                WorldlinesPerSec: 0d,
                FrontierNodes: 0,
                TranspositionPrunes: 0L,
                ActiveTranspositionEntries: 0,
                CompletedTurnLayers: 0,
                PlayDepth: 0,
                CandidateVersion: 0L,
                HasCandidate: false,
                Won: false,
                Survives: false,
                OnlyDeathRoutesFound: false,
                ProjectedBattleHpLost: 0,
                BattleHpLostSoFar: battleHpLostSoFar,
                ProjectedEndHp: 0,
                EndPlayerMaxHp: rootPlayerMaxHp,
                EndEnemyHp: 0,
                CombatEndedTurn: 0,
                RouteTurn: 0,
                PaidPotionsUsed: 0,
                TotalPotionsUsed: 0,
                PlannedPotionIds: Array.Empty<string>(),
                PlannedPotionNamesZh: Array.Empty<string>(),
                PreviewActions: Array.Empty<string>(),
                StopReason: string.Empty,
                BoundaryReason: string.Empty,
                TimestampUnixMs: timestampUnixMs);
            _lastSnapshot = snapshot;
            return snapshot;
        }
    }

    public LiveSearchProgressSnapshot? TryBuildProgressSnapshot(SolverProgress progress, long timestampUnixMs, out long sequence)
    {
        lock (_gate)
        {
            if (_closed)
            {
                sequence = 0L;
                return null;
            }
            sequence = ++_sequence;

            long elapsedMs = Math.Max(0L, progress.ElapsedMilliseconds);
            long reviewed = Math.Max(0L, progress.ReviewedWorldlines);
            double worldlinesPerSec = UpdateSpeedLocked(elapsedMs, reviewed);

            SolverSpeculativeRoutePreview? spec = progress.SpeculativeRoutePreview;
            SolverInterimResult? interim = progress.CurrentBestResult;
            SolverCurrentTurnPreview? curPreview = progress.CurrentTurnPreview;
            bool hasCandidate = spec != null || interim != null;
            long candidateVersion = spec?.CandidateVersion ?? curPreview?.CandidateVersion ?? 0L;

            IReadOnlyList<string> plannedPotionIds;
            IReadOnlyList<string> plannedPotionNamesZh;
            IReadOnlyList<string> previewActions;
            if (candidateVersion > 0L)
            {
                if (candidateVersion != _cachedCandidateVersion)
                {
                    _cachedCandidateVersion = candidateVersion;
                    _cachedPotionIds = spec?.PlannedPotionIds is { Length: > 0 } ids
                        ? ids
                        : Array.Empty<string>();
                    _cachedPotionNamesZh = MapPotionNames(_cachedPotionIds);
                    IReadOnlyList<PlanAction>? turnActions = curPreview?.Actions
                        ?? spec?.Turns.FirstOrDefault(t => t.Turn == turnNumber)?.Actions;
                    _cachedPreviewActions = turnActions is { Count: > 0 }
                        ? FormatPreviewActions(turnActions, turnNumber)
                        : Array.Empty<string>();
                }
                plannedPotionIds = _cachedPotionIds;
                plannedPotionNamesZh = _cachedPotionNamesZh;
                previewActions = _cachedPreviewActions;
            }
            else
            {
                plannedPotionIds = Array.Empty<string>();
                plannedPotionNamesZh = Array.Empty<string>();
                previewActions = Array.Empty<string>();
            }

            long resolvedBaseBudgetMs = progress.BaseBudgetMilliseconds > 0L
                ? progress.BaseBudgetMilliseconds
                : baseBudgetMs;
            long resolvedExtendedBudgetMs = progress.MaxExtendedBudgetMilliseconds > 0L
                ? progress.MaxExtendedBudgetMilliseconds
                : extendedBudgetMs;
            long resolvedEffectiveBudgetMs = progress.EffectiveBudgetMilliseconds > 0L
                ? progress.EffectiveBudgetMilliseconds
                : (progress.RequestBudgetMilliseconds > 0 ? progress.RequestBudgetMilliseconds : resolvedBaseBudgetMs);
            int resolvedDop = progress.EffectiveDop > 0 ? progress.EffectiveDop : configuredDop;
            int routeTurn = interim is { RouteTurn: > 0 }
                ? interim.RouteTurn
                : (spec?.Turns is { Count: > 0 } turns ? turns[^1].Turn : 0);

            LiveSearchProgressSnapshot snapshot = new(
                SearchId: searchId,
                State: "searching",
                EncounterId: encounterId,
                EncounterTitleZh: encounterTitleZh,
                RoomType: roomType,
                TurnNumber: turnNumber,
                PassIndex: progress.PassIndex,
                PhaseKind: (int)progress.PhaseKind,
                PhaseTextZh: FormatPhaseTextZh(progress.PhaseKind, progress.PhaseFocusTurn),
                ElapsedMs: elapsedMs,
                BaseBudgetMs: resolvedBaseBudgetMs,
                ExtendedBudgetMs: resolvedExtendedBudgetMs,
                EffectiveBudgetMs: resolvedEffectiveBudgetMs,
                IsExtended: progress.IsExtended,
                EarlyStopEligible: earlyStopEligible,
                EarlyStopTriggered: false,
                SearchDop: resolvedDop,
                ExpandedNodes: Math.Max(0, progress.ExpandedNodes),
                ReviewedWorldlines: reviewed,
                BattleReviewedWorldlinesTotal: priorBattleReviewedWorldlines + reviewed,
                WorldlinesPerSec: worldlinesPerSec,
                FrontierNodes: Math.Max(0, progress.FrontierNodes),
                TranspositionPrunes: Math.Max(0L, progress.TranspositionPrunes),
                ActiveTranspositionEntries: Math.Max(0, progress.ActiveTranspositionEntries),
                CompletedTurnLayers: Math.Max(0, progress.CompletedTurnLayers),
                PlayDepth: Math.Max(0, progress.PlayDepth),
                CandidateVersion: candidateVersion,
                HasCandidate: hasCandidate,
                Won: spec?.Won ?? interim?.Won ?? false,
                Survives: spec?.Survives ?? interim?.Survives ?? false,
                OnlyDeathRoutesFound: spec?.OnlyDeathRoutesFound ?? interim?.OnlyDeathRoutesFound ?? false,
                ProjectedBattleHpLost: spec?.ProjectedBattleHpLost ?? interim?.ProjectedBattleHpLost ?? 0,
                BattleHpLostSoFar: spec?.BattleHpLostSoFar ?? battleHpLostSoFar,
                ProjectedEndHp: interim?.PlayerHp ?? 0,
                EndPlayerMaxHp: interim is { EndPlayerMaxHp: > 0 } ? interim.EndPlayerMaxHp : rootPlayerMaxHp,
                EndEnemyHp: interim?.EnemyHp ?? 0,
                CombatEndedTurn: spec?.CombatEndedTurn ?? interim?.CombatEndedTurn ?? 0,
                RouteTurn: routeTurn,
                PaidPotionsUsed: interim?.OptionalPaidPotionCount ?? 0,
                TotalPotionsUsed: spec?.ProjectedBattlePotionCount ?? interim?.ProjectedBattlePotionCount ?? 0,
                PlannedPotionIds: plannedPotionIds,
                PlannedPotionNamesZh: plannedPotionNamesZh,
                PreviewActions: previewActions,
                StopReason: string.Empty,
                BoundaryReason: string.Empty,
                TimestampUnixMs: timestampUnixMs);
            _lastSnapshot = snapshot;
            return snapshot;
        }
    }

    public LiveSearchProgressSnapshot? TryBuildDoneSnapshot(
        SolverResult result,
        long battleReviewedWorldlinesTotal,
        long timestampUnixMs,
        out long sequence)
    {
        lock (_gate)
        {
            if (_closed)
            {
                sequence = 0L;
                return null;
            }
            _closed = true;
            sequence = ++_sequence;

            long elapsedMs = Math.Max(0L, (long)Math.Round(result.TotalSearchElapsed.TotalMilliseconds));
            long reviewed = Math.Max(0L, result.TotalExpandedNodes);
            double worldlinesPerSec = elapsedMs >= 100L
                ? reviewed * 1000.0d / elapsedMs
                : (elapsedMs > 0L && reviewed > 0L ? reviewed * 1000.0d / elapsedMs : _emaSpeed);
            bool isExtended = result.WasBudgetExtended;
            long effectiveBudgetMs = isExtended ? extendedBudgetMs : baseBudgetMs;
            bool won = result.CombatEndedTurn.HasValue
                && result.Snapshot.AllEnemiesDead
                && !result.Snapshot.PlayerDead;
            bool survives = !result.Snapshot.PlayerDead;
            IReadOnlyList<string> plannedPotionIds = result.PlannedPotionIds.Length > 0
                ? result.PlannedPotionIds
                : Array.Empty<string>();
            IReadOnlyList<string> plannedPotionNamesZh = MapPotionNames(plannedPotionIds);
            IReadOnlyList<string> previewActions = FormatPreviewActions(result.BestNode.Actions, result.StartTurnNumber);
            long candidateVersion = (_lastSnapshot?.CandidateVersion ?? 0L) + 1L;
            long ttPrunes = result.TotalTranspositionPrunes > 0L
                ? result.TotalTranspositionPrunes
                : Math.Max(0, result.TranspositionBranchesPruned);
            int passIndex = result.CompletedPassCount > 0
                ? result.CompletedPassCount
                : (_lastSnapshot?.PassIndex ?? 0);
            int dop = result.EffectiveSearchDop > 0 ? result.EffectiveSearchDop : configuredDop;
            int paidPotions = result.OptionalPaidPotionCount;
            if (paidPotions == 0 && result.ExactTerminalRouteKey is { OptionalPaidPotionCount: > 0 } exactKey)
                paidPotions = exactKey.OptionalPaidPotionCount;

            LiveSearchProgressSnapshot snapshot = new(
                SearchId: searchId,
                State: "done",
                EncounterId: encounterId,
                EncounterTitleZh: encounterTitleZh,
                RoomType: roomType,
                TurnNumber: turnNumber,
                PassIndex: passIndex,
                PhaseKind: _lastSnapshot?.PhaseKind ?? (int)SearchPhaseKind.None,
                PhaseTextZh: result.WasRestoredFromCache ? "命中缓存路线" : "计算完成",
                ElapsedMs: elapsedMs,
                BaseBudgetMs: baseBudgetMs,
                ExtendedBudgetMs: extendedBudgetMs,
                EffectiveBudgetMs: effectiveBudgetMs,
                IsExtended: isExtended,
                EarlyStopEligible: earlyStopEligible,
                EarlyStopTriggered: result.EarlyStopTriggered,
                SearchDop: dop,
                ExpandedNodes: Math.Max(0, result.ExpandedNodes),
                ReviewedWorldlines: reviewed,
                BattleReviewedWorldlinesTotal: Math.Max(priorBattleReviewedWorldlines, battleReviewedWorldlinesTotal),
                WorldlinesPerSec: worldlinesPerSec,
                FrontierNodes: 0,
                TranspositionPrunes: ttPrunes,
                ActiveTranspositionEntries: Math.Max(0, result.TranspositionCount),
                CompletedTurnLayers: Math.Max(0, result.SearchedTurns),
                PlayDepth: 0,
                CandidateVersion: candidateVersion,
                HasCandidate: true,
                Won: won,
                Survives: survives,
                OnlyDeathRoutesFound: result.OnlyDeathRoutesFound,
                ProjectedBattleHpLost: result.ProjectedBattleHpLost,
                BattleHpLostSoFar: result.BattleHpLostSoFar,
                ProjectedEndHp: result.Snapshot.PlayerHp,
                EndPlayerMaxHp: result.Snapshot.PlayerMaxHp > 0 ? result.Snapshot.PlayerMaxHp : rootPlayerMaxHp,
                EndEnemyHp: result.Snapshot.EnemyHp,
                CombatEndedTurn: result.CombatEndedTurn ?? 0,
                RouteTurn: result.Snapshot.Turn,
                PaidPotionsUsed: paidPotions,
                TotalPotionsUsed: result.ProjectedBattlePotionCount,
                PlannedPotionIds: plannedPotionIds,
                PlannedPotionNamesZh: plannedPotionNamesZh,
                PreviewActions: previewActions,
                StopReason: result.StopReason.ToString(),
                BoundaryReason: result.BoundaryReason.ToString(),
                TimestampUnixMs: timestampUnixMs);
            _lastSnapshot = snapshot;
            return snapshot;
        }
    }

    public LiveSearchProgressSnapshot? TryBuildTerminalSnapshot(
        string stopReason,
        string phaseTextZh,
        long battleReviewedWorldlinesTotal,
        long timestampUnixMs,
        out long sequence)
    {
        lock (_gate)
        {
            if (_closed)
            {
                sequence = 0L;
                return null;
            }
            _closed = true;
            sequence = ++_sequence;

            LiveSearchProgressSnapshot baseSnap = _lastSnapshot ?? new(
                SearchId: searchId,
                State: "done",
                EncounterId: encounterId,
                EncounterTitleZh: encounterTitleZh,
                RoomType: roomType,
                TurnNumber: turnNumber,
                PassIndex: 0,
                PhaseKind: 0,
                PhaseTextZh: phaseTextZh,
                ElapsedMs: 0L,
                BaseBudgetMs: baseBudgetMs,
                ExtendedBudgetMs: extendedBudgetMs,
                EffectiveBudgetMs: baseBudgetMs,
                IsExtended: false,
                EarlyStopEligible: earlyStopEligible,
                EarlyStopTriggered: false,
                SearchDop: configuredDop,
                ExpandedNodes: 0L,
                ReviewedWorldlines: 0L,
                BattleReviewedWorldlinesTotal: priorBattleReviewedWorldlines,
                WorldlinesPerSec: 0d,
                FrontierNodes: 0,
                TranspositionPrunes: 0L,
                ActiveTranspositionEntries: 0,
                CompletedTurnLayers: 0,
                PlayDepth: 0,
                CandidateVersion: 0L,
                HasCandidate: false,
                Won: false,
                Survives: false,
                OnlyDeathRoutesFound: false,
                ProjectedBattleHpLost: 0,
                BattleHpLostSoFar: battleHpLostSoFar,
                ProjectedEndHp: 0,
                EndPlayerMaxHp: rootPlayerMaxHp,
                EndEnemyHp: 0,
                CombatEndedTurn: 0,
                RouteTurn: 0,
                PaidPotionsUsed: 0,
                TotalPotionsUsed: 0,
                PlannedPotionIds: Array.Empty<string>(),
                PlannedPotionNamesZh: Array.Empty<string>(),
                PreviewActions: Array.Empty<string>(),
                StopReason: stopReason,
                BoundaryReason: string.Empty,
                TimestampUnixMs: timestampUnixMs);

            LiveSearchProgressSnapshot snapshot = baseSnap with
            {
                State = "done",
                PhaseTextZh = phaseTextZh,
                FrontierNodes = 0,
                BattleReviewedWorldlinesTotal = Math.Max(baseSnap.BattleReviewedWorldlinesTotal, battleReviewedWorldlinesTotal),
                StopReason = stopReason,
                TimestampUnixMs = timestampUnixMs,
            };
            _lastSnapshot = snapshot;
            return snapshot;
        }
    }

    public void MarkClosed()
    {
        lock (_gate)
            _closed = true;
    }

    private double UpdateSpeedLocked(long elapsedMs, long reviewed)
    {
        long deltaMs = elapsedMs - _prevElapsedMs;
        long deltaReviewed = reviewed - _prevReviewed;
        if (deltaMs >= 80L && deltaReviewed >= 0L)
        {
            double instant = deltaReviewed * 1000.0d / deltaMs;
            _emaSpeed = _hasEma ? (0.35d * instant + 0.65d * _emaSpeed) : instant;
            _hasEma = true;
            _prevElapsedMs = elapsedMs;
            _prevReviewed = reviewed;
            return _emaSpeed;
        }
        if (_hasEma)
            return _emaSpeed;
        return elapsedMs >= 100L ? reviewed * 1000.0d / elapsedMs : 0d;
    }

    private IReadOnlyList<string> MapPotionNames(IReadOnlyList<string> potionIds)
    {
        if (potionIds.Count == 0)
            return Array.Empty<string>();
        string[] names = new string[potionIds.Count];
        for (int i = 0; i < potionIds.Count; i++)
        {
            string id = potionIds[i];
            names[i] = potionNamesZh.TryGetValue(id, out string? name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : id;
        }
        return names;
    }

    private static IReadOnlyList<string> FormatPreviewActions(IReadOnlyList<PlanAction> actions, int turnNumber)
    {
        if (actions.Count == 0)
            return Array.Empty<string>();
        List<string>? formatted = null;
        for (int i = 0; i < actions.Count; i++)
        {
            PlanAction action = actions[i];
            if (action.Turn != turnNumber || !action.IsExecutable)
                continue;
            string title = action.Kind == PlanActionKind.UsePotion
                ? (!string.IsNullOrWhiteSpace(action.PotionTitle) ? action.PotionTitle : action.PotionId)
                : (!string.IsNullOrWhiteSpace(action.CardTitle) ? action.CardTitle : action.CardId);
            if (string.IsNullOrWhiteSpace(title))
                continue;
            string entry = string.IsNullOrWhiteSpace(action.TargetName)
                ? title
                : $"{title} → {action.TargetName}";
            formatted ??= new List<string>(MaxPreviewActions);
            formatted.Add(entry);
            if (formatted.Count >= MaxPreviewActions)
                break;
        }
        return formatted is { Count: > 0 } ? formatted.ToArray() : Array.Empty<string>();
    }

    private static string FormatPhaseTextZh(SearchPhaseKind phaseKind, int phaseFocusTurn)
    {
        string template = SearchPhaseText.SourceTemplate(phaseKind, phaseFocusTurn);
        return phaseKind == SearchPhaseKind.RefiningEndgame && phaseFocusTurn > 0
            ? string.Format(CultureInfo.InvariantCulture, template, phaseFocusTurn)
            : template;
    }
}
