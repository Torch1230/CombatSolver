using System.Diagnostics;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;

namespace CombatSolver;

internal enum SearchReason
{
    Manual,
    AutoTurnStart,
    Deploy,
    FullAuto,
    DeploymentDrift,
    PlanExhausted,
}

internal sealed record CombatExecutionStatsForBugReport(
    int SearchesStarted,
    int ContinuationsReused,
    int RoutesRestored,
    int SolverDeployCount,
    int SolverActionCount,
    int PlayerActionCount,
    int SystemActionCount,
    int? LastSolverDeployedTurn,
    string ControlMode,
    string? EngineBackend,
    bool VanillaContentGatePassed);

internal static partial class SolverController
{
    private static SolverCombatSession _combat = new();
    private static SolverSearchSession? _search;
    private static SolverDeploymentSession? _deployment;
    private static CombatBugReportClassificationSnapshot? _lastBugReportClassification;
    private static CombatExecutionStatsForBugReport? _lastCombatExecutionStats;
    private static string? _lastReplanAudit;
    private static int _combatSolverDeploysCompleted;
    private static int _combatSolverActionCount;
    private static int _combatPlayerActionCount;
    private static int _combatSystemActionCount;
    private static bool _combatSawRustSuccess;
    private static bool _combatSawRustFallback;
    private static bool _combatSawCSharpSearch;
    private static int _nextSearchGeneration;
    private static int _combatLifecycleGeneration;
    private static bool _solverDisabled;
    private static bool _stopFullAutoOnCombatEnd;
    private static bool _stopFullAutoOnDeathTurn = true;
    private static bool _stopFullAutoOnWorseRecalculation = true;
    internal const int FullAutoConsecutiveDriftReplanLimit = 3;
    private static int? _fullAutoDriftTurn;
    private static LiveCombatStamp? _fullAutoDriftStamp;
    private static int _fullAutoConsecutiveDriftReplans;
    private static SolverResult? _lastFullAutoDeploymentResult;
    private static LiveCombatStamp? _lastFullAutoDeploymentStamp;
    private static readonly HashSet<string> DeployedCardIdsForTesting = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> DeployedPotionIdsForTesting = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Task> PendingSearchReferenceReleases = [];
    private static readonly List<Task> PendingDeploymentReferenceReleases = [];
    private static readonly List<Task> PendingDeferredSearchReleases = [];
    private static readonly List<Task> PendingCombatDeferredOperations = [];
    private static int _searchReferenceReleaseScheduledCountForTesting;
    private static int _searchReferenceReleaseCompletedCountForTesting;
    private static int _searchCtsDisposeCountForTesting;
    private static int _deploymentReferenceReleaseScheduledCountForTesting;
    private static int _deploymentReferenceReleaseCompletedCountForTesting;
    private static int _deploymentCtsDisposeCountForTesting;
    private static CancellationTokenSource? _deferredSearchCts;
    private static int _deferredSearchId;
    private static CancellationTokenSource _combatDeferredOperationCancellation = new();
    private static volatile string? _liveLastStopReason;
    private static long _liveLastActionUtcMs;
    private static long _nextLiveSearchId;

    public static bool IsSearching
        => _search != null
           || _deferredSearchCts != null
           || PlayerTurnSetupCoordinator.IsSearching;
    public static bool IsDeploying => _deployment != null;
    public static bool IsStoppingSearch
        => _search?.Interaction.StopRequested == true || PlayerTurnSetupCoordinator.IsStoppingSearch;
    public static bool SolverDisabled => _solverDisabled;
    public static bool CanApplyCurrentTurn
        => _search is { } search
               && !search.Cancellation.IsCancellationRequested
               && search.Interaction.CurrentTakeoverRequest == null
               && search.Interaction.CanAcceptTakeover
               && Volatile.Read(ref search.Interaction.Progress)?.CurrentTurnPreview != null
           || PlayerTurnSetupCoordinator.CanApplyCurrentTurn;
    public static bool IsApplyingCurrentTurn
        => _search?.Interaction.IsApplyingCurrentTurn == true
           || PlayerTurnSetupCoordinator.IsApplyingCurrentTurn;
    public static bool CanAdoptCurrentRoute
        => SearchProgressGuards.CanAdoptCurrentRoute(
            hasActiveSearch: _search is { Cancellation.IsCancellationRequested: false },
            hasTakeoverRequest: _search?.Interaction.CurrentTakeoverRequest != null,
            canAcceptTakeover: _search?.Interaction.CanAcceptTakeover == true,
            hasRenderedAdoptionSeed: _search?.Interaction.RenderedRouteAdoptionSeed != null,
            hasCurrentStoppedRoute: HasCurrentStoppedRoute(),
            canTurnSetupAdopt: PlayerTurnSetupCoordinator.CanAdoptCurrentRoute);
    public static bool IsAdoptingCurrentRoute
        => _search?.Interaction.IsAdoptingRoute == true
           || PlayerTurnSetupCoordinator.IsAdoptingCurrentRoute;


    internal static void InvalidateRenderedRouteAdoptionSeed()
    {
        if (_search != null)
            _search.Interaction.RenderedRouteAdoptionSeed = null;
        PlayerTurnSetupCoordinator.InvalidateRenderedRouteAdoptionSeed();
    }

    internal static void InvalidateStalePreviewForInteraction(SearchInteractionState? interaction)
        => interaction?.ResetForSearch();

    private static void InvalidateStaleRouteCandidatesForPolicyChange()
    {
        _combat.ContinuationSource = null;
        _combat.PendingCompleteProjectionBaseline = null;
        _combat.StoppedSearch = null;
        if (_search is { } search)
        {
            InvalidateStalePreviewForInteraction(search.Interaction);
            CancelSearch();
        }
        PlayerTurnSetupCoordinator.InvalidateStaleSearchPreview(cancelActiveSearch: true);
    }

    public static bool CanExecuteCurrentTurn
    {
        get
        {
            CombatState? state = CombatManager.Instance.DebugOnlyGetState();
            if (state == null || !CombatManager.Instance.IsInProgress)
                return false;
            return _combat.LatestResult != null
                    && _combat.LatestStamp == LiveCombatStamp.Capture(state)
                || !_combat.RouteFrozen && PlayerTurnSetupCoordinator.CanTakeOverTurnSetup(state);
        }
    }

    /// <summary>
    /// True whenever the current run is a networked multiplayer session (host or client).
    /// The solver must stay fully inert in this case: the game's own multiplayer turn
    /// synchronization has no concept of a client silently auto-planning another player's turn.
    /// </summary>
    public static bool IsMultiplayerSession
        => RunManager.Instance.IsInProgress && RunManager.Instance.NetService.Type.IsMultiplayer();

    public static bool FullAutoEnabled => _combat.FullAutoEnabled;
    public static bool RouteFrozen => _combat.RouteFrozen;
    public static bool HasRetainedRoute => _combat.LatestResult != null || _combat.ContinuationSource != null;
    public static bool AutomaticSearchPaused => _combat.AutomaticSearchPaused;
    public static bool AutomaticCalculationEnabled => SolverSettings.Current.AutomaticCalculationEnabled;
    internal static bool ShouldAutomaticallySearchNextTurn
        => FullAutoEnabled || AutomaticCalculationEnabled && !_combat.RouteFrozen;

    public static void SetRouteFrozen(NGame host, CombatState state, bool frozen)
    {
        AssertMainThread();
        if (_solverDisabled || IsSearching || IsDeploying || !ReferenceEquals(_combat.State, state))
            return;
        if (frozen && !HasRetainedRoute)
            return;
        _combat.RouteFrozen = frozen;
        if (frozen)
        {
            _combat.FullAutoEnabled = false;
            ResetFullAutoDriftReplanState();
            CancelDeferredSearch();
            ShowRetainedOrManualReady(host);
        }
        else if (AutomaticCalculationEnabled
                 && _combat.LatestStamp != LiveCombatStamp.Capture(state)
                 && CanSolve(state, out _))
        {
            RequestSearch(host, state, SearchReason.Manual);
        }
        else
            ShowRetainedOrManualReady(host);
        SolverOverlay.RefreshControls();
    }
    public static bool HasCalculatedThisCombat => _combat.SearchesStarted > 0 || _combat.LatestResult != null;
    internal static int SearchesStartedForTesting => _combat.SearchesStarted;
    public static bool StopFullAutoOnCombatEnd => _stopFullAutoOnCombatEnd;
    public static bool StopFullAutoOnDeathTurn => _stopFullAutoOnDeathTurn;
    public static bool StopFullAutoOnWorseRecalculation => _stopFullAutoOnWorseRecalculation;
    public static SolverTheftPolicy? TheftPolicy => _combat.TheftPolicy;
    internal static long ReviewedWorldlinesTotal => _combat.ReviewedWorldlinesTotal;
    internal static long CurrentCombatInputSequence => _combat.Divergence.CurrentInputSequence;
    internal static SolverResult? CurrentResultForBugReport => _combat.LatestResult ?? _combat.ContinuationSource;
    internal static string ReplanAuditForBugReport
        => CombatManager.Instance.IsInProgress || string.IsNullOrEmpty(_lastReplanAudit)
            ? DescribeReplanAudit()
            : _lastReplanAudit;
    internal static string BuildBugReportDescription(string playerDescription)
        => CombatBugReportDescription.AppendAutomaticClassification(
            playerDescription,
            CaptureBugReportClassificationForExport(),
            CaptureEnvironmentForBugReport());
    internal static int UnexpectedReplanCount
        => _combat.ReplanCounts.GetValueOrDefault(ReplanCause.StateMismatch)
           + _combat.ReplanCounts.GetValueOrDefault(ReplanCause.DeploymentDrift);
    internal static string ControlModeForBugReport
        => _combat.ManualControlObserved
            ? "manual_plus_solver"
            : "solver_only";
    internal static int? LastSolverDeployedTurnForBugReport => _combat.LastSolverDeployedTurn;
    internal static string? EngineBackendForBugReport
    {
        get
        {
            if (_combatSawRustFallback || InCombatSolverBackendState.LastFallbackCodeForTesting != null)
                return "rust_fallback";
            InCombatBackendKind active = InCombatSolverBackendState.ActiveBackendForTesting;
            InCombatBackendKind last = InCombatSolverBackendState.LastUsedBackendForTesting;
            if (_combatSawRustSuccess || active == InCombatBackendKind.RustKernel || last == InCombatBackendKind.RustKernel)
                return "rust";
            if (_combatSawCSharpSearch || active == InCombatBackendKind.HotKernel || last == InCombatBackendKind.HotKernel || _combat.SearchesStarted > 0)
                return "csharp";
            return null;
        }
    }
    internal static CombatExecutionStatsForBugReport CaptureCombatExecutionStatsForExport()
        => CombatManager.Instance.IsInProgress || _lastCombatExecutionStats == null
            ? CaptureCombatExecutionStats()
            : _lastCombatExecutionStats;
    internal static EnvironmentClassification CaptureEnvironmentForBugReport(bool forceRefresh = false)
        => CombatBugReportUploadPolicy.CaptureEnvironmentClassification(
            CaptureCombatExecutionStatsForExport().VanillaContentGatePassed,
            forceRefresh: forceRefresh);
    internal static SolverResult? LastCompletedResultForTesting { get; private set; }
    internal static bool HasActiveSearchSessionForTesting => _search != null;
    internal static SolverResult? LastTurnSetupResultForTesting { get; private set; }
    internal static Exception? LastSearchFailureForTesting { get; private set; }
    internal static Action<SearchPolicySnapshot>? BeforeHotKernelSearchForTesting { get; set; }
    internal static bool LastFullAutoStoppedForWorseRecalculationForTesting { get; private set; }
    internal static bool LastFullAutoStoppedAtLiveRiskForTesting { get; private set; }
    internal static bool LastFullAutoPausedForConsecutiveDriftForTesting { get; private set; }
    internal static int? LastReusedTurnForTesting { get; private set; }
    internal static int? LastReusedProjectedBattleHpLostForTesting { get; private set; }
    internal static int UnexpectedReplanCountForTesting
        => UnexpectedReplanCount;
    internal static int ManualDivergenceCountForTesting
        => _combat.ReplanCounts.GetValueOrDefault(ReplanCause.ManualDivergence);
    internal static bool AllowsPlayerUploadGuidance
        => _combat.UploadPolicy.AllowsPlayerUploadGuidance;
    internal static bool BugReportUploadRecommended
        => CombatBugReportDescription.ShouldRecommendAutoUpload(
            AllowsPlayerUploadGuidance,
            CaptureBugReportClassification());
    internal static long LastDeployedActionStartedAtMillisecondsForTesting { get; private set; }
    internal static Task LastCombatReferenceReleaseForTesting { get; private set; } = Task.CompletedTask;
    internal static int CombatLifecycleGeneration
        => Volatile.Read(ref _combatLifecycleGeneration);
    internal static int SearchReferenceReleaseScheduledCountForTesting
        => Volatile.Read(ref _searchReferenceReleaseScheduledCountForTesting);
    internal static int SearchReferenceReleaseCompletedCountForTesting
        => Volatile.Read(ref _searchReferenceReleaseCompletedCountForTesting);
    internal static int SearchCtsDisposeCountForTesting
        => Volatile.Read(ref _searchCtsDisposeCountForTesting);
    internal static int PendingSearchReferenceReleaseCountForTesting
        => PendingSearchReferenceReleases.Count(static task => !task.IsCompleted);
    internal static bool WasCardDeployedForTesting(string cardId)
        => DeployedCardIdsForTesting.Contains(cardId);
    internal static bool WasPotionDeployedForTesting(string potionId)
        => DeployedPotionIdsForTesting.Contains(potionId);

    internal static void CancelSearchForTesting()
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("搜索会话取消入口只能在无人测试中使用。");
        CancelSearch();
    }


    private static bool HasCurrentStoppedRoute()
    {
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        return state != null
            && CombatManager.Instance.IsInProgress
            && _combat.StoppedSearch is { StoppedResult: not null, StoppedStamp: { } stamp }
            && stamp == LiveCombatStamp.Capture(state);
    }

    private static bool TryAdoptStoppedRoute()
    {
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        NGame? host = NGame.Instance;
        if (state == null || host == null || _combat.StoppedSearch is not { } stopped)
            return false;
        LiveCombatStamp stamp = LiveCombatStamp.Capture(state);
        long stoppedRootInputSequence = stopped.StoppedRootInputSequence
            ?? _combat.Divergence.CurrentInputSequence;
        SolverResult? result = stopped.TakeStoppedResult(stamp);
        _combat.StoppedSearch = null;
        if (result == null)
            return false;

        _combat.LatestResult = result;
        _combat.LatestStamp = stamp;
        _combat.ContinuationSource = result;
        _combat.Divergence.RecordValidatedRoute(stoppedRootInputSequence);
        BattleDamageTracker.RegisterPlan(state, result);
        SolverOverlaySnapshot snapshot = SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
            result,
            UnexpectedReplanCount > 0,
            _combat.ReviewedWorldlinesTotal);
        SolverOverlay.ShowResult(host, MarkRouteAdopted(snapshot));
        SolverOverlay.RefreshControls();
        Entry.Logger.Info(
            $"[CombatSolver/Test] STOPPED_ROUTE_ADOPTED turn={result.StartTurnNumber} actions={result.BestNode.Actions.Count}");
        return true;
    }

    internal static Task StartCombatDeferredOperation(
        Func<CancellationToken, Task> operationFactory)
    {
        AssertMainThread();
        ArgumentNullException.ThrowIfNull(operationFactory);
        CancellationToken token = _combatDeferredOperationCancellation.Token;
        Task operation = RunCombatDeferredOperationAsync(operationFactory, token);
        PendingCombatDeferredOperations.RemoveAll(static task => task.IsCompleted);
        if (!operation.IsCompleted)
            PendingCombatDeferredOperations.Add(operation);
        return operation;
    }

    private static async Task RunCombatDeferredOperationAsync(
        Func<CancellationToken, Task> operationFactory,
        CancellationToken token)
    {
        try
        {
            await operationFactory(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Reset owns cancellation. The operation remains in the reference-release barrier
            // until its state machine has dropped every captured combat/result reference.
        }
    }

    internal static async Task<(
        bool StaleCompletionPreservedCurrentSession,
        bool BarrierWaitedForBothOperations,
        int ReleasesScheduled,
        int ReleasesCompleted,
        int CancellationsDisposed)> ExerciseDeploymentSessionLifecycleForTestingAsync()
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("部署会话生命周期测试只能在无人测试中使用。");
        PendingDeploymentReferenceReleases.RemoveAll(static task => task.IsCompleted);
        if (_deployment != null || PendingDeploymentReferenceReleases.Count != 0)
            throw new InvalidOperationException("部署会话生命周期测试要求控制器初始空闲。");

        int releasesScheduledBefore = Volatile.Read(
            ref _deploymentReferenceReleaseScheduledCountForTesting);
        int releasesCompletedBefore = Volatile.Read(
            ref _deploymentReferenceReleaseCompletedCountForTesting);
        int cancellationsDisposedBefore = Volatile.Read(
            ref _deploymentCtsDisposeCountForTesting);
        TaskCompletionSource firstCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        SolverDeploymentSession first = new() { Operation = firstCompletion.Task };
        _deployment = first;
        CancelDeployment();
        SolverDeploymentSession second = new() { Operation = secondCompletion.Task };
        _deployment = second;
        CompleteDeployment(first);
        bool staleCompletionPreservedCurrentSession = ReferenceEquals(_deployment, second);
        CancelDeployment();
        Task referenceRelease = DrainDeploymentReferenceReleases();
        bool barrierWaitedForBothOperations = !referenceRelease.IsCompleted;
        firstCompletion.TrySetResult();
        barrierWaitedForBothOperations &= !referenceRelease.IsCompleted;
        secondCompletion.TrySetResult();
        await referenceRelease.ConfigureAwait(false);

        return (
            staleCompletionPreservedCurrentSession,
            barrierWaitedForBothOperations,
            Volatile.Read(ref _deploymentReferenceReleaseScheduledCountForTesting)
                - releasesScheduledBefore,
            Volatile.Read(ref _deploymentReferenceReleaseCompletedCountForTesting)
                - releasesCompletedBefore,
            Volatile.Read(ref _deploymentCtsDisposeCountForTesting)
                - cancellationsDisposedBefore);
    }

    internal static bool IsCurrentCombatLifecycle(
        CombatState combat,
        int lifecycleGeneration)
        => lifecycleGeneration == Volatile.Read(ref _combatLifecycleGeneration)
           && CombatManager.Instance.IsInProgress
           && !CombatManager.Instance.IsOverOrEnding
           && ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), combat);

    internal static bool RecordTurnSetupFailure(
        CombatState combat,
        int lifecycleGeneration,
        Exception exception,
        bool parallelSearchWasEnabled = false)
    {
        AssertMainThread();
        if (!IsCurrentCombatLifecycle(combat, lifecycleGeneration))
        {
            Entry.Logger.Info(
                $"[CombatSolver/Test] TURN_SETUP_FAILURE_IGNORED reason=stale_lifecycle " +
                $"operation_epoch={lifecycleGeneration} " +
                $"current_epoch={Volatile.Read(ref _combatLifecycleGeneration)}");
            return false;
        }
        _combat.UploadPolicy.Observe(combat);
        _combat.BugReportIssues.RecordFailure(
            CombatBugReportIssueKind.TurnSetupFailure,
            exception);
        Entry.Logger.Error(
            $"[CombatSolver/Test] TURN_SETUP_FAILURE exception={exception.GetBaseException()}");
        if (NGame.Instance is { } host)
            SolverOverlay.Show(host, FormatTurnSetupFailure(exception, parallelSearchWasEnabled));
        return true;
    }

    internal static bool RecordTurnSetupStateMismatch(
        CombatState combat,
        int lifecycleGeneration,
        string difference)
    {
        AssertMainThread();
        if (!IsCurrentCombatLifecycle(combat, lifecycleGeneration))
        {
            Entry.Logger.Info(
                $"[CombatSolver/Test] TURN_SETUP_MISMATCH_IGNORED reason=stale_lifecycle " +
                $"operation_epoch={lifecycleGeneration} " +
                $"current_epoch={Volatile.Read(ref _combatLifecycleGeneration)}");
            return false;
        }
        _combat.UploadPolicy.Observe(combat);
        _combat.BugReportIssues.Record(
            CombatBugReportIssueKind.TurnSetupStateMismatch,
            difference);
        SolverOverlay.RefreshControls();
        return true;
    }

    public static void ApplyPersistentSettings(SolverSettingsSnapshot settings)
    {
        _solverDisabled = settings.SolverDisabled;
        _stopFullAutoOnCombatEnd = settings.StopFullAutoOnCombatEnd;
        _stopFullAutoOnDeathTurn = settings.StopFullAutoOnDeathTurn;
        _stopFullAutoOnWorseRecalculation = settings.StopFullAutoOnWorseRecalculation;
    }

    /// <summary>
    /// 显示服务器名字的取值口。游戏内一律是默认值（直接问 Godot），
    /// 只有 tools/search/OfflineSearchHarness 这种不启动 Godot 的进程会把它换成固定的 "headless"。
    /// </summary>
    internal static Func<string> DisplayServerNameProvider { get; set; } = static () => DisplayServer.GetName();

    internal static SearchPolicySnapshot CaptureSearchPolicy(
        SolverSettingsSnapshot settings,
        CombatState state,
        bool includeTurnSetup,
        SolverTheftPolicy? theftPolicy,
        SearchInteractionState? interaction = null)
    {
        int maxDegreeOfParallelism = UnattendedTestRunner.SearchMaxDegreeOfParallelismOverride
            ?? settings.SearchMaxDegreeOfParallelism;
        if (maxDegreeOfParallelism < 1
            || maxDegreeOfParallelism > SolverWeights.MaximumSearchMaxDegreeOfParallelism)
        {
            throw new InvalidOperationException(
                $"搜索并行度必须在 1..{SolverWeights.MaximumSearchMaxDegreeOfParallelism} 之间，" +
                $"实际为 {maxDegreeOfParallelism}。");
        }
        RoomType? encounterRoomType = ResolveEffectiveCombatRoomType(state);
        int baseSolveSeconds = Math.Clamp(
            encounterRoomType switch
            {
                RoomType.Boss => settings.LiveBossMaxCombatSolveSeconds ?? settings.MaxCombatSolveSeconds,
                RoomType.Elite => settings.LiveEliteMaxCombatSolveSeconds ?? settings.MaxCombatSolveSeconds,
                RoomType.Monster => settings.LiveNormalMaxCombatSolveSeconds ?? settings.MaxCombatSolveSeconds,
                _ => settings.LiveNormalMaxCombatSolveSeconds ?? settings.MaxCombatSolveSeconds,
            },
            SolverSettings.MinimumMaxCombatSolveSeconds,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        double unwonExtendMaxSeconds = encounterRoomType switch
        {
            RoomType.Boss when settings.LiveBossUnwonExtendMaxSeconds > baseSolveSeconds
                => Math.Clamp(settings.LiveBossUnwonExtendMaxSeconds, 0, SolverSettings.MaximumMaxCombatSolveSeconds),
            RoomType.Elite when settings.LiveEliteUnwonExtendMaxSeconds > baseSolveSeconds
                => Math.Clamp(settings.LiveEliteUnwonExtendMaxSeconds, 0, SolverSettings.MaximumMaxCombatSolveSeconds),
            _ => 0d,
        };
        int? postPassEarlyStopMaxHpLoss = encounterRoomType == RoomType.Monster && settings.LiveHallwayEarlyStopEnabled
            ? Math.Clamp(settings.LiveNormalEarlyStopHpLoss, 0, 100)
            : null;
        double postPassEarlyStopMinSeconds = postPassEarlyStopMaxHpLoss.HasValue
            && double.IsFinite(settings.LiveNormalEarlyStopMinSeconds)
            ? Math.Clamp(settings.LiveNormalEarlyStopMinSeconds, 0d, 60d)
            : 0d;
        double stagnationMultiplier = double.IsFinite(settings.LivePaidPotionStagnationMultiplier)
            ? Math.Clamp(settings.LivePaidPotionStagnationMultiplier, 1.0d, 3.0d)
            : 1.5d;
        double winStagnationStopSeconds = 0d;
        double paidPotionStagnationStopSeconds = 0d;
        double winStagnationMinSeconds = 0d;
        if (encounterRoomType == RoomType.Monster
            && double.IsFinite(settings.LiveNormalWinStagnationSeconds)
            && settings.LiveNormalWinStagnationSeconds > 0d)
        {
            winStagnationStopSeconds = Math.Clamp(settings.LiveNormalWinStagnationSeconds, 0d, 60d);
            paidPotionStagnationStopSeconds = winStagnationStopSeconds * stagnationMultiplier;
            double normalEarlyMin = double.IsFinite(settings.LiveNormalEarlyStopMinSeconds)
                ? Math.Clamp(settings.LiveNormalEarlyStopMinSeconds, 0d, 60d)
                : 0d;
            winStagnationMinSeconds = Math.Min(winStagnationStopSeconds, Math.Max(2.0d, normalEarlyMin));
        }
        else if (encounterRoomType == RoomType.Elite
            && double.IsFinite(settings.LiveEliteWinStagnationSeconds)
            && settings.LiveEliteWinStagnationSeconds > 0d)
        {
            winStagnationStopSeconds = Math.Clamp(settings.LiveEliteWinStagnationSeconds, 0d, 120d);
            paidPotionStagnationStopSeconds = winStagnationStopSeconds * stagnationMultiplier;
            winStagnationMinSeconds = Math.Min(winStagnationStopSeconds, 3.0d);
        }
        else if (encounterRoomType == RoomType.Boss
            && double.IsFinite(settings.LiveBossWinStagnationSeconds)
            && settings.LiveBossWinStagnationSeconds > 0d)
        {
            winStagnationStopSeconds = Math.Clamp(settings.LiveBossWinStagnationSeconds, 0d, 300d);
            paidPotionStagnationStopSeconds = winStagnationStopSeconds * stagnationMultiplier;
            winStagnationMinSeconds = Math.Min(winStagnationStopSeconds, 10.0d);
        }

        SolverSearchProfile profile = UnattendedTestRunner.CheckpointProfileOverride
            ?? (baseSolveSeconds != settings.MaxCombatSolveSeconds
                ? settings.Profile with { SoftTimeBudgetMilliseconds = checked(baseSolveSeconds * 1000) }
                : settings.Profile);
        SearchPolicySnapshot policy = new(
            profile,
            settings.PotionPolicy,
            CapturePotionStrategy(state, settings.PotionPolicy, settings.PotionThresholds),
            settings.EnableDetailedDiagnosticLogs,
            UnattendedTestRunner.VerifyIncrementalSearch,
            UnattendedTestRunner.FixedSearchBudget,
            UnattendedTestRunner.MeasureSearchPhases,
            maxDegreeOfParallelism,
            UnattendedTestRunner.SearchBudgetOverrideMilliseconds,
            includeTurnSetup,
            theftPolicy,
            settings.ActTransitionBossHpStrategy,
            settings.FinalBossHpStrategy,
            settings.AcceptableBattleHpLoss,
            new SearchDiagnosticsSink(
                Entry.Logger.Journal.Bind("info"),
                Entry.Logger.Journal.Bind("debug")))
        {
            Interaction = interaction,
            PredictPotionReward = settings.PredictPotionReward,
            TranspositionPruningDisabledMask =
                UnattendedTestRunner.TranspositionPruningDisabledMaskOverride,
            TranspositionEntryLimit = UnattendedTestRunner.TranspositionEntryLimitOverride
                ?? SearchPolicySnapshot.DefaultTranspositionEntryLimit,
            Act3BossStrategy = UnattendedTestRunner.Act3BossStrategyOverride != false
                && SearchPolicySnapshot.IsAct3BossEncounter(state.RunState.CurrentActIndex, state.Encounter?.Id.Entry),
            // 这里记的是玩家填的原始值；「不考虑局外收益」的折算交给快照上的 Effective* 一处做，
            // 免得两边各判一次而走岔。问题包里两样都在，方便看出当时是填了额度还是开了开关。
            GrowthBudgets = settings.GrowthBudgets,
            RelicTargets = RelicCounterCatalog.Capture(state, settings.RelicStrategyEnabled, settings.RelicCounterRules),
            StopAtAcceptableBattleHpLoss = settings.StopAtAcceptableBattleHpLoss,
            BrightestFlameMaxHpLossLimit = settings.BrightestFlameMaxHpLossLimit,
            GrowthOpportunityTargets = GrowthOpportunityPolicy.Capture(state),
            IgnoreLongTermRewards = settings.IgnoreLongTermRewards,
            AdaptiveEscalationEnabled = settings.AdaptiveEscalationEnabled,
            MaxCombatSolveSeconds = baseSolveSeconds,
            UnwonExtendMaxSeconds = unwonExtendMaxSeconds,
            PostPassEarlyStopMaxHpLoss = postPassEarlyStopMaxHpLoss,
            PostPassEarlyStopMinSeconds = postPassEarlyStopMinSeconds,
            WinStagnationStopSeconds = winStagnationStopSeconds,
            PaidPotionStagnationStopSeconds = paidPotionStagnationStopSeconds,
            WinStagnationMinSeconds = winStagnationMinSeconds,
        };
        CombatBugReportExporter.RecordSearchPolicy(state, policy);
        return policy;
    }

    public static void BeginCombat(ICombatState? state)
    {
        AssertMainThread();
        ResetCore("combat_starting");
        if (state is CombatState contentState)
            _combat.UploadPolicy.Observe(contentState);
        _combat.FullAutoEnabled = !_solverDisabled
            && state is CombatState { Players.Count: 1 }
            && SolverSettings.Current.AutoEnableFullAuto;
        DeployedCardIdsForTesting.Clear();
        DeployedPotionIdsForTesting.Clear();
        LastDeployedActionStartedAtMillisecondsForTesting = 0;
        NativeChoiceRuntime.ResetTraceForTesting();
        LastTurnSetupResultForTesting = null;
        LastReusedTurnForTesting = null;
        LastReusedProjectedBattleHpLostForTesting = null;
        BattleDamageTracker.Begin(state);
        CombatBugReportExporter.BeginCombat(state);
        _combat.TheftPolicy = state is CombatState combat && TheftEncounterStrategy.IsApplicable(combat)
            ? SolverTheftPolicy.PreserveResources
            : null;
        if (state is CombatState activeCombat)
            ReconcilePersistedPotionDirectives(activeCombat);
        Entry.Logger.Info(
            $"[CombatSolver/Test] THEFT_POLICY_INIT policy={_combat.TheftPolicy?.ToString() ?? "-"}");
    }

    private static void RecordReviewedWorldlines(SolverResult result)
    {
        if (result.WasRestoredFromCache)
            return;
        if (!_combat.ReviewedWorldlineResults.Add(result))
            return;
        long reviewed = result.TotalExpandedNodes;
        _combat.ReviewedWorldlinesTotal = checked(_combat.ReviewedWorldlinesTotal + reviewed);
    }

    internal static bool ActivateTurnSetupResult(
        NGame host,
        CombatState state,
        int lifecycleGeneration,
        SolverResult result,
        long? rootCaptureInputSequence = null)
    {
        AssertMainThread();
        Player? player = LocalContext.GetMe(state);
        if (!IsCurrentCombatLifecycle(state, lifecycleGeneration)
            || _solverDisabled
            || _combat.AutomaticSearchPaused
            || !CombatManager.Instance.IsInProgress
            || state.Players.Count != 1
            || state.CurrentSide != CombatSide.Player
            || player?.PlayerCombatState?.Phase != PlayerTurnPhase.Play
            || result.TurnSetupPlayState is not { } expected
            || ContinuationStamp.CaptureLive(state) != expected)
        {
            Entry.Logger.Info("[CombatSolver/Test] TURN_SETUP_RESULT_REJECT reason=live_state_changed");
            return false;
        }

        LiveCombatStamp stamp = LiveCombatStamp.Capture(state);
        CancelSearch();
        ResetFullAutoDriftReplanState();
        RecordReviewedWorldlines(result);
        _combat.State = state;
        _combat.LatestResult = result;
        _combat.LatestStamp = stamp;
        _combat.ContinuationSource = result.ResultScope == SolverResultScope.CurrentTurnAdoption
            ? null
            : result;
        _combat.Divergence.RecordValidatedRoute(
            rootCaptureInputSequence ?? _combat.Divergence.CurrentInputSequence);
        if (!result.WasRestoredFromCache)
        {
            _combat.SearchesStarted++;
            _combat.ReplanCounts[ReplanCause.InitialSearch] = _combat.ReplanCounts.GetValueOrDefault(ReplanCause.InitialSearch) + 1;
        }
        else
            _combat.RoutesRestored++;
        if (UnattendedTestRunner.IsActive)
        {
            LastCompletedResultForTesting = result;
            LastTurnSetupResultForTesting = result;
        }
        BattleDamageTracker.RegisterPlan(state, result);
        CombatBugReportExporter.RecordCheckpoint(
            state,
            result.ResultScope switch
            {
                SolverResultScope.CurrentTurnAdoption => "turn_setup_current_turn_adopted",
                SolverResultScope.RouteAdoption => "turn_setup_route_adopted",
                _ => "turn_setup_result",
            },
            result,
            DescribeReplanAudit());
        SolverOverlaySnapshot snapshot = result.ResultScope == SolverResultScope.CurrentTurnAdoption
            ? SolverOverlaySnapshot.CaptureCurrentTurn(SolverCurrentTurnPreview.FromResult(result))
            : SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                result,
                UnexpectedReplanCount > 0,
                _combat.ReviewedWorldlinesTotal);
        if (result.ResultScope == SolverResultScope.RouteAdoption)
            snapshot = MarkRouteAdopted(snapshot);
        SolverOverlay.ShowResult(host, snapshot);
        Entry.Logger.Info(
            $"[CombatSolver/Test] TURN_SETUP_RESULT_ACCEPTED turn={player.PlayerCombatState.TurnNumber} " +
            $"scope={result.ResultScope}");
        Entry.Logger.Info(SolverDiagnostics.DescribeResult(result));
        if (_combat.FullAutoEnabled
            && result.ResultScope != SolverResultScope.CurrentTurnAdoption)
        {
            Task fullAutoTask = StartCombatDeferredOperation(
                token => StartFullAutoAfterTurnSetupAsync(host, state, result, token));
            if (UnattendedAsyncActivityTracker.IsRequestActive)
                fullAutoTask = UnattendedAsyncActivityTracker.Track(fullAutoTask);
            TaskHelper.RunSafely(fullAutoTask);
        }
        return true;
    }

    internal static void ShowTurnSetupResultPreview(NGame host, SolverResult result)
    {
        AssertMainThread();
        RecordReviewedWorldlines(result);
        SolverOverlaySnapshot snapshot = result.ResultScope == SolverResultScope.CurrentTurnAdoption
            ? SolverOverlaySnapshot.CaptureCurrentTurn(SolverCurrentTurnPreview.FromResult(result))
            : SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                result,
                UnexpectedReplanCount > 0,
                _combat.ReviewedWorldlinesTotal);
        if (result.ResultScope == SolverResultScope.RouteAdoption)
            snapshot = MarkRouteAdopted(snapshot);
        SolverOverlay.ShowResult(host, snapshot);
        SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Succeeded);
        Entry.Logger.Info(
            $"[CombatSolver/Test] TURN_SETUP_RESULT_PREVIEW turn={result.StartTurnNumber} " +
            $"scope={result.ResultScope} native_choice_pending=true");
        Entry.Logger.Info(SolverDiagnostics.DescribeResult(result));
    }

    internal static void ShowTurnSetupContinuationPreview(
        NGame host,
        CombatState state,
        int turn)
    {
        AssertMainThread();
        if (!ReferenceEquals(_combat.State, state)
            || _combat.ContinuationSource is not { } source)
        {
            throw new InvalidOperationException("回合准备页面没有可显示的既有跨回合路线。");
        }
        SolverOverlay.ShowResult(
            host,
            SolverOverlaySnapshot.CapturePendingTurnSetup(
                source,
                BattleDamageTracker.Observe(state),
                turn,
                UnexpectedReplanCount > 0,
                _combat.ReviewedWorldlinesTotal));
        Entry.Logger.Info(
            $"[CombatSolver/Test] TURN_SETUP_RESULT_PREVIEW turn={turn} " +
            "source=continuation native_choice_pending=true");
    }

    internal static void StartDeploymentAfterTurnSetup(
        NGame host,
        CombatState state,
        SolverResult result)
    {
        Task deploymentTask = StartCombatDeferredOperation(
            token => StartDeploymentAfterTurnSetupAsync(host, state, result, token));
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            deploymentTask = UnattendedAsyncActivityTracker.Track(deploymentTask);
        TaskHelper.RunSafely(deploymentTask);
    }

    internal static bool TryGetPlannedTurnSetupChoices(
        CombatState state,
        int turn,
        out IReadOnlyList<PlanCardChoice>? choices)
    {
        AssertMainThread();
        choices = null;
        if (!ReferenceEquals(_combat.State, state)
            || _combat.ContinuationSource is not { } source
            || !source.Continuations.Any(item => item.StartTurnNumber == turn))
        {
            return false;
        }

        PlanAction? previousEndTurn = source.BestNode.Actions.FirstOrDefault(action =>
            action.Turn == turn - 1
            && (action.Kind == PlanActionKind.EndTurn || action.EndsPlayerTurn));
        PlanCardChoice[] planned = previousEndTurn?.TurnStartChoices?
            .Where(choice => choice.Timing == PlanChoiceTiming.PlayerTurnStart)
            .ToArray() ?? [];
        if (planned.Length == 0)
            return false;
        choices = planned;
        return true;
    }

    internal static void ResumeAfterTurnSetup(
        NGame host,
        CombatState state,
        int lifecycleGeneration,
        int turn,
        bool deployWhenReady = false,
        bool waitForDeploymentDelay = false)
    {
        // The native auto-pre-play phase must return before its caller unpauses
        // actions and the preceding deployment can release its session.
        Task resume = StartCombatDeferredOperation(token => ResumeAfterTurnSetupAsync(
            host, state, lifecycleGeneration, turn, deployWhenReady, waitForDeploymentDelay, token));
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            resume = UnattendedAsyncActivityTracker.Track(resume);
        TaskHelper.RunSafely(resume);
    }

    private static async Task ResumeAfterTurnSetupAsync(
        NGame host,
        CombatState state,
        int lifecycleGeneration,
        int turn,
        bool deployWhenReady = false,
        bool waitForDeploymentDelay = false,
        CancellationToken token = default)
    {
        SolverCombatSession session = _combat;
        session.TurnSetupResumeState = state;
        bool searchRequested = false;
        try
        {
            token.ThrowIfCancellationRequested();
            long deadline = System.Environment.TickCount64 + 30_000;
            while (CombatManager.Instance.IsInProgress
                   && !CombatManager.Instance.IsOverOrEnding
                   && ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)
                   && (LocalContext.GetMe(state)?.PlayerCombatState?.Phase != PlayerTurnPhase.Play
                       || CombatManager.Instance.PlayerActionsDisabled
                       || _deployment != null))
            {
                if (System.Environment.TickCount64 >= deadline)
                    throw new TimeoutException("回合准备页面完成后 30 秒内没有进入可复用状态。");
                await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
                token.ThrowIfCancellationRequested();
            }

            if (!IsCurrentCombatLifecycle(state, lifecycleGeneration)
                || _solverDisabled
                || !CombatManager.Instance.IsInProgress
                || CombatManager.Instance.IsOverOrEnding
                || !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)
                || LocalContext.GetMe(state)?.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } playerState
                || playerState.TurnNumber != turn)
            {
                return;
            }

            if (waitForDeploymentDelay)
                await WaitForTurnStartDeploymentDelayAsync(host, turn, token);

            if (!IsCurrentCombatLifecycle(state, lifecycleGeneration)
                || _solverDisabled
                || !CombatManager.Instance.IsInProgress
                || CombatManager.Instance.IsOverOrEnding
                || !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)
                || LocalContext.GetMe(state)?.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } resumedState
                || resumedState.TurnNumber != turn)
            {
                return;
            }

            SearchReason resumedReason = session.ManualSearchAfterTurnSetupRequested
                ? SearchReason.Manual
                : SearchReason.AutoTurnStart;
            session.ManualSearchAfterTurnSetupRequested = false;
            session.TurnSetupResumeState = null;
            if (resumedReason == SearchReason.AutoTurnStart && !ShouldAutomaticallySearchNextTurn)
            {
                RefreshRetainedRouteAtPlayableTurn(host, state);
                ShowRetainedOrManualReady(host);
                return;
            }
            searchRequested = true;
            RequestSearch(host, state, resumedReason, deployWhenReady);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordTurnSetupFailure(state, lifecycleGeneration, ex);
            throw;
        }
        finally
        {
            if (ReferenceEquals(session.TurnSetupResumeState, state))
                session.TurnSetupResumeState = null;
            if (!searchRequested && ReferenceEquals(_combat, session))
                session.ManualSearchAfterTurnSetupRequested = false;
        }
    }

    internal static bool ManualSearchAfterTurnSetupRequested
        => _combat.ManualSearchAfterTurnSetupRequested;

    internal static void QueueManualSearchAfterTurnSetup()
    {
        AssertMainThread();
        _combat.ManualSearchAfterTurnSetupRequested = true;
    }

    private static async Task StartFullAutoAfterTurnSetupAsync(
        NGame host,
        CombatState state,
        SolverResult result,
        CancellationToken token)
    {
        long deadline = System.Environment.TickCount64 + 30_000;
        while (CombatManager.Instance.IsInProgress
               && !CombatManager.Instance.IsOverOrEnding
               && (_deployment != null || CombatManager.Instance.PlayerActionsDisabled))
        {
            if (System.Environment.TickCount64 >= deadline)
                throw new TimeoutException("回合准备完成后 30 秒内没有进入可部署状态。");
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            token.ThrowIfCancellationRequested();
        }
        await WaitForTurnStartDeploymentDelayAsync(host, result.StartTurnNumber, token);
        token.ThrowIfCancellationRequested();
        if (_combat.FullAutoEnabled
            && ReferenceEquals(_combat.LatestResult, result)
            && IsSamePlayableTurn(state, result.StartTurnNumber))
        {
            StartFullAutoDeployment(host, state, result);
        }
    }

    private static async Task StartDeploymentAfterTurnSetupAsync(
        NGame host,
        CombatState state,
        SolverResult result,
        CancellationToken token)
    {
        long deadline = System.Environment.TickCount64 + 30_000;
        while (CombatManager.Instance.IsInProgress
               && !CombatManager.Instance.IsOverOrEnding
               && (_deployment != null || CombatManager.Instance.PlayerActionsDisabled))
        {
            if (System.Environment.TickCount64 >= deadline)
                throw new TimeoutException("回合准备完成后 30 秒内没有进入可部署状态。");
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            token.ThrowIfCancellationRequested();
        }
        await WaitForTurnStartDeploymentDelayAsync(host, result.StartTurnNumber, token);
        token.ThrowIfCancellationRequested();
        if (!_combat.FullAutoEnabled
            && ReferenceEquals(_combat.LatestResult, result)
            && IsSamePlayableTurn(state, result.StartTurnNumber))
        {
            StartDeployment(host, state, result);
        }
    }

    public static void RequestSearch(NGame host, CombatState state, SearchReason reason, bool deployWhenReady = false)
    {
        AssertMainThread();
        _combat.UploadPolicy.Observe(state);
        if (reason == SearchReason.Manual)
            _combat.RouteFrozen = false;
        if (_combat.ShowcaseMode && reason != SearchReason.AutoTurnStart)
        {
            StopShowcaseRoute(host, "战斗状态与录像路线不一致，已停止执行。");
            return;
        }
        if (reason == SearchReason.AutoTurnStart && !ShouldAutomaticallySearchNextTurn)
        {
            ShowRetainedOrManualReady(host);
            return;
        }
        int? searchTurn = LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber;
        // Turn setup and TurnStarted can complete in either order. The first accepted
        // request owns this turn; a late automatic callback must keep its active plan.
        if (reason == SearchReason.AutoTurnStart
            && (ReferenceEquals(_combat.State, state)
                    && (_combat.LatestResult?.StartTurnNumber == searchTurn || _combat.LastSolverDeployedTurn == searchTurn)
                || _search is { } active && ReferenceEquals(active.State, state) && active.StartTurnNumber == searchTurn
                || _deployment is { } deploying && ReferenceEquals(deploying.State, state) && deploying.StartTurnNumber == searchTurn))
        {
            Entry.Logger.Info($"[CombatSolver/Test] AUTO_SEARCH_ALREADY_OWNED turn={searchTurn}");
            return;
        }
        _combat.StoppedSearch = null;
        SolverDispatcher.Ensure(host);
        if (_combat.DeployAfterTurnSetupTurn == searchTurn)
        {
            deployWhenReady = true;
            _combat.DeployAfterTurnSetupTurn = null;
            Entry.Logger.Info("[CombatSolver/Test] DEPLOY_RESUME reason=turn_setup_completed");
        }
        else if (_combat.DeployAfterTurnSetupTurn != null)
        {
            _combat.DeployAfterTurnSetupTurn = null;
        }
        // A direct request can arrive after the barrier opened but before the deferred
        // callback reached the dispatcher. The newest request owns the search slot.
        CancelDeferredSearch();
        if (reason == SearchReason.Manual)
        {
            ResetFullAutoDriftReplanState();
            if (_combat.AutomaticSearchPaused)
                Entry.Logger.Info("[CombatSolver/Test] AUTOMATIC_SEARCH_RESUMED reason=manual_recalculate");
            _combat.AutomaticSearchPaused = false;
            if (PlayerTurnSetupCoordinator.TryRecalculatePendingChoice(host, state))
            {
                _combat.PendingCompleteProjectionBaseline = null;
                Entry.Logger.Info(
                    "[CombatSolver/Test] SEARCH_RESTARTED reason=manual_recalculate_pending_turn_setup");
                return;
            }
            bool queuedAfterTurnSetup = PlayerTurnSetupCoordinator.TryQueueManualRecalculation(state);
            if (!queuedAfterTurnSetup && ReferenceEquals(_combat.TurnSetupResumeState, state))
            {
                QueueManualSearchAfterTurnSetup();
                queuedAfterTurnSetup = true;
                Entry.Logger.Info(
                    "[CombatSolver/Test] TURN_SETUP_MANUAL_RECALCULATE_QUEUED phase=resuming_play");
            }
            if (queuedAfterTurnSetup)
            {
                _combat.PendingCompleteProjectionBaseline = null;
                SolverOverlay.Show(
                    host,
                    "[b]战斗路线求解器[/b]\n等待当前回合开始选择完成后重新计算。");
                Entry.Logger.Info(
                    "[CombatSolver/Test] SEARCH_DEFERRED reason=manual_recalculate_after_turn_setup");
                return;
            }
        }
        else if (_combat.AutomaticSearchPaused)
        {
            _combat.FullAutoEnabled = false;
            ResetFullAutoDriftReplanState();
            Entry.Logger.Info($"[CombatSolver/Test] SEARCH_REJECT reason=user_stopped request={reason}");
            SolverOverlay.ShowSearchStopped(host);
            return;
        }
        // Queue completion includes post-action victory checks; a paused choice also keeps
        // its action completion pending even when the queue temporarily has no ready work.
        ActionExecutor actionExecutor = RunManager.Instance.ActionExecutor;
        Task nativeActionBarrier = actionExecutor.CurrentlyRunningAction is { } runningAction
            ? Task.WhenAll(actionExecutor.FinishedExecutingActions(), runningAction.CompletionTask)
            : actionExecutor.FinishedExecutingActions();
        if (!nativeActionBarrier.IsCompleted)
        {
            DeferSearchUntilRootCaptureBarrier(host, state, reason, deployWhenReady, nativeActionBarrier);
            return;
        }
        nativeActionBarrier.GetAwaiter().GetResult();
        ReplanCause replanCause = reason switch
        {
            SearchReason.AutoTurnStart => ReplanCause.InitialSearch,
            SearchReason.DeploymentDrift => ReplanCause.DeploymentDrift,
            SearchReason.PlanExhausted => ReplanCause.PlanExhausted,
            _ => ReplanCause.ExplicitRequest,
        };
        SearchBoundaryReason? previousBoundary = _combat.ContinuationSource?.BoundaryReason;
        if (reason != SearchReason.AutoTurnStart)
        {
            _combat.PendingCompleteProjectionBaseline = null;
        }
        if (!CanSolve(state, out string rejection))
        {
            SolverOverlay.Show(host, $"[b]战斗路线求解器[/b]\n{rejection}");
            Entry.Logger.Info($"[CombatSolver/Test] SEARCH_REJECT reason={rejection}");
            return;
        }
        bool checkpointRecorded = false;

        string setupStage = "hot_root";
        try
        {
            long rootCaptureInputSequence = _combat.Divergence.CurrentInputSequence;
            CapturedHotRoot capturedHotRoot = CombatRootSnapshot.CaptureHotRoot(state);
            CombatBugReportExporter.RecordCheckpoint(
                state,
                $"search_request_{reason}",
                CurrentResultForBugReport,
                DescribeReplanAudit(),
                precomputedStateText: capturedHotRoot.ContinuationStamp.StateText);
            checkpointRecorded = true;

            setupStage = "battle_damage";
            BattleDamageSnapshot battleDamage = BattleDamageTracker.Observe(state);
            setupStage = "live_stamp";
            LiveCombatStamp stamp = LiveCombatStamp.FromContinuation(capturedHotRoot.ContinuationStamp);
            if (replanCause is ReplanCause.DeploymentDrift or ReplanCause.PlanExhausted)
                _combat.Worldline.Invalidate(CauseToken(replanCause));
            _combat.Worldline.ObserveSearchRoot(state, capturedHotRoot);
            if (replanCause == ReplanCause.ExplicitRequest)
            {
                replanCause = _combat.Divergence.ClassifyExplicitRequest(
                    hasPreviousResult: _combat.LatestResult != null,
                    liveStateChanged: _combat.LatestStamp is { } previousStamp && previousStamp != stamp);
            }
            setupStage = "full_auto_drift_guard";
            LastFullAutoPausedForConsecutiveDriftForTesting = false;
            if (TryPauseFullAutoOnConsecutiveDriftReplan(
                    host,
                    state,
                    reason,
                    searchTurn!.Value,
                    stamp,
                    ref deployWhenReady))
            {
                return;
            }
            setupStage = "continuation";
            ContinuationStamp? continuationStamp = reason == SearchReason.AutoTurnStart && _combat.ContinuationSource != null
                ? capturedHotRoot.ContinuationStamp
                : null;
            if (continuationStamp != null
                && _combat.ContinuationSource!.TryCreateContinuation(
                    continuationStamp,
                    LocalContext.GetMe(state)!.Creature.CurrentHp,
                    battleDamage,
                    out SolverResult? reused))
            {
                CancelSearch();
                _combat.State = state;
                _combat.LatestResult = reused;
                _combat.LatestStamp = stamp;
                _combat.Divergence.RecordValidatedRoute(rootCaptureInputSequence);
                _combat.ContinuationsReused++;
                if (UnattendedTestRunner.IsActive)
                {
                    LastCompletedResultForTesting = reused;
                    LastReusedTurnForTesting = reused!.StartTurnNumber;
                    LastReusedProjectedBattleHpLostForTesting = reused.ProjectedBattleHpLost;
                }
                BattleDamageTracker.RegisterPlan(state, reused!);
                CombatBugReportExporter.RecordCheckpoint(
                    state,
                    "search_reused",
                    reused,
                    DescribeReplanAudit(),
                    precomputedStateText: capturedHotRoot.ContinuationStamp.StateText);
                SolverOverlay.ShowResult(
                    host,
                    SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                        reused!,
                        UnexpectedReplanCount > 0,
                        _combat.ReviewedWorldlinesTotal));
                Entry.Logger.Info($"[CombatSolver/Test] SEARCH_REUSED from_turn={reused!.ReusedFromTurn} turn={reused.StartTurnNumber} validation=exact_state_text remaining_turns={reused.SearchedTurns}");
                Entry.Logger.Info(SolverDiagnostics.DescribeResult(reused));
                if (_combat.FullAutoEnabled)
                    StartFullAutoDeployment(host, state, reused);
                else if (deployWhenReady)
                    StartDeployment(host, state, reused);
                return;
            }

            if (continuationStamp != null)
            {
                _combat.PendingCompleteProjectionBaseline = null;
                int currentTurn = LocalContext.GetMe(state)!.PlayerCombatState!.TurnNumber;
                CachedContinuation? expected = _combat.ContinuationSource!.Continuations
                    .FirstOrDefault(item => item.StartTurnNumber == currentTurn);
                _combat.LastContinuationDifferences = expected == null
                    ? ["field=continuation expected={cached_turn_missing} actual={live_turn_present}"]
                    : expected.ExpectedState.DescribeDifferences(continuationStamp);
                string difference = _combat.LastContinuationDifferences[0];
                replanCause = _combat.Divergence.ClassifyContinuationMiss(
                    currentTurn,
                    hasExpectedContinuation: expected != null);
                if (_combat.Divergence.ShouldEstablishCompleteProjectionBaseline(
                        replanCause,
                        _combat.ContinuationSource.BoundaryReason == SearchBoundaryReason.None
                            && _combat.ContinuationSource.CombatEndedTurn.HasValue))
                {
                    _combat.PendingCompleteProjectionBaseline = new CompleteProjectionBaseline(
                        _combat.ContinuationSource.StartTurnNumber,
                        _combat.ContinuationSource.ProjectedBattleHpLost,
                        difference);
                }
                Entry.Logger.Info(
                    $"[CombatSolver/Test] SEARCH_REUSE_MISS turn={currentTurn} " +
                    $"reason={CauseToken(replanCause)} cached_turns={_combat.ContinuationSource.Continuations.Count} " +
                    $"previous_boundary={_combat.ContinuationSource.BoundaryReason} diff_count={_combat.LastContinuationDifferences.Count} {difference}");
                if (_combat.LastContinuationDifferences.Count > 0)
                {
                    for (int index = 0; index < _combat.LastContinuationDifferences.Count; index++)
                    {
                        Entry.Logger.Info(
                            $"[CombatSolver/Debug] STATE_DIFF index={index} " +
                            _combat.LastContinuationDifferences[index]);
                    }
                }
            }

            if (_combat.ShowcaseMode)
            {
                StopShowcaseRoute(host, "新回合状态与预计算续接点不一致。");
                return;
            }
            _combat.ContinuationSource = null;
            CancelSearch();
            SolverSearchSession search = new(
                ++_nextSearchGeneration,
                state,
                stamp,
                deployWhenReady)
            {
                ReplanCause = replanCause,
                RootCaptureInputSequence = rootCaptureInputSequence,
                StartTurnNumber = searchTurn!.Value,
            };
            _search = search;
            CancellationToken token = search.Cancellation.Token;
            int generation = search.Generation;
            _combat.SearchesStarted++;
            _combat.ReplanCounts[replanCause] = _combat.ReplanCounts.GetValueOrDefault(replanCause) + 1;
            if (replanCause == ReplanCause.ManualDivergence)
                MarkManualControlObserved("continuation_divergence");
            setupStage = "display_names";
            SolverDisplayNames displayNames = SolverDisplayNames.Capture(state);
            setupStage = "settings";
            SolverSettingsSnapshot settings = SolverSettings.Capture();
            SolverTheftPolicy? theftPolicy = ResolveTheftPolicy(state);
            SearchPolicySnapshot searchPolicy = CaptureSearchPolicy(
                settings,
                state,
                includeTurnSetup: false,
                theftPolicy: theftPolicy,
                interaction: search.Interaction);
            search.MaxDegreeOfParallelism = searchPolicy.MaxDegreeOfParallelism;
            setupStage = "combat_root_snapshot";
            CombatRootSnapshot rootSnapshot = CombatRootSnapshot.Capture(
                state,
                settings.PredictPotionReward,
                settings.PotionThresholds,
                capturedHotRoot);
            Entry.Logger.Info(
                $"[CombatSolver/Test] COMBAT_ROOT_CAPTURE generation={generation} " +
                $"elapsed_ms={rootSnapshot.CaptureElapsedMilliseconds:F3} " +
                $"cards={rootSnapshot.CapturedCardCount} powers={rootSnapshot.CapturedPowerCount} " +
                $"potion_reward={rootSnapshot.PotionRewardOutlook.Forecast}" +
                $"/{rootSnapshot.PotionRewardOutlook.ForecastPotionId ?? "-"}" +
                $"/credit={rootSnapshot.PotionRewardOutlook.ReplacementHpCredit}");
            search.PotionRewardOutlook = rootSnapshot.PotionRewardOutlook;
            search.WorldlineInput = WorldlineSearchInput.Capture(rootSnapshot, battleDamage, searchPolicy, settings);
            _combat.State = state;
            _combat.LatestResult = null;
            _combat.LatestStamp = null;
            LastCompletedResultForTesting = null;
            LastSearchFailureForTesting = null;
            LastFullAutoStoppedForWorseRecalculationForTesting = false;
            LastFullAutoStoppedAtLiveRiskForTesting = false;

            Player player = LocalContext.GetMe(state)!;
            int turn = player.PlayerCombatState!.TurnNumber;
            RunStatistics.Activity(state);
            SolverOverlay.ShowSearching(
                host,
                turn,
                deployWhenReady,
                _combat.ReviewedWorldlinesTotal,
                rootSnapshot.PotionRewardOutlook,
                battleDamage);
            string roomTypeLabel = FormatLiveRoomType(ResolveEffectiveCombatRoomType(state));
            Entry.Logger.Info(
                $"[CombatSolver/Test] SEARCH_REQUEST generation={generation} reason={reason} " +
                $"cause={CauseToken(replanCause)} previous_boundary={previousBoundary?.ToString() ?? "-"} " +
                $"room_type={roomTypeLabel} " +
                $"turn={turn} deploy_when_ready={deployWhenReady} " +
                $"theft_policy={theftPolicy?.ToString() ?? "-"} " +
                $"act_transition_boss_hp_strategy={searchPolicy.ActTransitionBossHpStrategy} " +
                $"final_boss_hp_strategy={searchPolicy.FinalBossHpStrategy} " +
                $"max_combat_solve_seconds={searchPolicy.MaxCombatSolveSeconds:0.###} " +
                $"max_solve_sec={searchPolicy.MaxCombatSolveSeconds:0.###} " +
                $"extend_max_sec={searchPolicy.UnwonExtendMaxSeconds:0.###} " +
                $"early_stop_hp={searchPolicy.PostPassEarlyStopMaxHpLoss?.ToString() ?? "-"} " +
                $"early_stop_min_sec={searchPolicy.PostPassEarlyStopMinSeconds:0.###} " +
                $"win_stag_sec={searchPolicy.WinStagnationStopSeconds:0.###} " +
                $"paid_stag_sec={searchPolicy.PaidPotionStagnationStopSeconds:0.###} " +
                $"stag_min_sec={searchPolicy.WinStagnationMinSeconds:0.###} " +
                $"max_dop={searchPolicy.MaxDegreeOfParallelism} " +
                $"relic_targets={FormatRelicTargetsSummary(searchPolicy.RelicTargets)} " +
                $"growth_targets={FormatGrowthTargetsSummary(searchPolicy.GrowthOpportunityTargets, searchPolicy.GrowthBudgets)} " +
                $"ignore_long_term_rewards={searchPolicy.IgnoreLongTermRewards.ToString().ToLowerInvariant()} " +
                $"brightest_flame_limit={searchPolicy.BrightestFlameMaxHpLossLimit?.ToString() ?? "-"}");
            Entry.Logger.Info(SolverDiagnostics.DescribeStart(
                state,
                searchPolicy.Profile));

            setupStage = "worker_schedule";
            SolvedRouteCache? routeCache = SolvedRouteCache.CaptureHotKernel(state, rootSnapshot, searchPolicy, battleDamage);
            PreparedInCombatRustKernelSearch? preparedRust = PrepareInCombatRustKernel(
                generation,
                state,
                rootSnapshot.HotRoot.Rules.InitialEncounterMonsterCount,
                settings,
                searchPolicy,
                battleDamage);
            search.LiveProgress = BeginLiveSearchProgress(
                state,
                player,
                displayNames,
                turn,
                searchPolicy,
                battleDamage);
            Task<SolverResult> solveTask = Task.Run(() =>
            {
                if (preparedRust is null
                    && reason is SearchReason.AutoTurnStart or SearchReason.Deploy or SearchReason.FullAuto
                    && routeCache?.Read(rootSnapshot.Forecast) is { } cached)
                {
                    token.ThrowIfCancellationRequested();
                    search.CompletedCSharpSearch = true;
                    return cached;
                }
                Entry.Logger.Info($"[CombatSolver/Test] SEARCH_WORKER_START generation={generation} thread={System.Environment.CurrentManagedThreadId} main_thread={NGame.IsMainThread()}");
                Thread worker = Thread.CurrentThread;
                ThreadPriority previousPriority = worker.Priority;
                worker.Priority = ThreadPriority.BelowNormal;
                try
                {
                    if (preparedRust is not null
                        && TrySolveWithRustKernel(
                            generation,
                            search,
                            rootSnapshot,
                            displayNames,
                            battleDamage,
                            searchPolicy,
                            preparedRust,
                            token,
                            out SolverResult? rustResult)
                        && rustResult is not null)
                    {
                        SolverResult finalizedRust = search.Interaction.FinalizeWorkerResult(rustResult);
                        if (!search.StoppedByUser)
                            token.ThrowIfCancellationRequested();
                        return finalizedRust;
                    }

                    token.ThrowIfCancellationRequested();
                    InCombatSolverBackendState.BeginActiveHotKernel(generation, searchPolicy.MaxDegreeOfParallelism);
                    SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
                    SolverResult result;
                    try
                    {
                        BeforeHotKernelSearchForTesting?.Invoke(searchPolicy);
                        result = HotSearchCoordinator.Solve(
                            rootSnapshot,
                            displayNames,
                            battleDamage,
                            searchPolicy,
                            token,
                            progress => PublishSearchProgress(search, progress));
                    }
                    catch
                    {
                        InCombatSolverBackendState.ClearActive(generation);
                        throw;
                    }
                    InCombatSolverBackendState.RecordHotKernelCompleted(generation, searchPolicy.MaxDegreeOfParallelism);
                    SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
                    SolverResult finalizedResult = search.Interaction.FinalizeWorkerResult(result);
                    token.ThrowIfCancellationRequested();
                    search.CompletedCSharpSearch = true;
                    if (SearchProgressGuards.ShouldStoreInRouteCache(
                            finalizedResult.ResultScope == SolverResultScope.SearchCompletion,
                            search.Interaction.StopRequested,
                            finalizedResult.IsPreliminary))
                    {
                        routeCache?.StoreFirst(finalizedResult);
                    }
                    return finalizedResult;
                }
                finally
                {
                    worker.Priority = previousPriority;
                }
            }, token);
            search.WorkerCompletion = solveTask;
            if (!UnattendedAsyncActivityTracker.IsRequestActive)
            {
                // Preserve the production continuation path exactly. The extra lifecycle
                // ownership is needed only while a reusable unattended request is active.
                solveTask.ContinueWith(task =>
                {
                    SolverDispatcher.Post(() => CompleteSearch(host, search, task));
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                search.CallbackScheduled = true;
                return;
            }

            IDisposable? unattendedActivity = UnattendedAsyncActivityTracker.BeginActivity();
            solveTask.ContinueWith(task =>
            {
                try
                {
                    SolverDispatcher.Post(() =>
                    {
                        try
                        {
                            CompleteSearch(host, search, task);
                        }
                        finally
                        {
                            unattendedActivity?.Dispose();
                        }
                    });
                }
                catch
                {
                    unattendedActivity?.Dispose();
                    throw;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            search.CallbackScheduled = true;
        }
        catch (Exception ex)
        {
            if (!checkpointRecorded)
            {
                CombatBugReportExporter.RecordCheckpoint(
                    state,
                    $"search_request_{reason}",
                    CurrentResultForBugReport,
                    DescribeReplanAudit());
            }
            _combat.BugReportIssues.RecordFailure(CombatBugReportIssueKind.SearchSetupFailure, ex);
            CancelSearch();
            ResetFullAutoDriftReplanState();
            _combat.State = null;
            _combat.LatestResult = null;
            _combat.LatestStamp = null;
            _combat.ContinuationSource = null;
            _combat.PendingCompleteProjectionBaseline = null;
            SolverOverlay.Show(
                host,
                FormatSearchSetupFailure(ex));
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Failed);
            Entry.Logger.Error(
                $"[CombatSolver/Test] SEARCH_SETUP_FAILURE stage={setupStage} " +
                $"reason={reason} exception={ex}");
        }
    }

    internal static string FormatSearchSetupFailure(Exception exception)
    {
        string title = $"[color={SolverUiTokens.Palette.DangerHex}][b]{SolverText.Get("搜索初始化失败")}[/b][/color]";
        if (exception.GetBaseException() is not IncompatibleGameplayModException incompatible)
        {
            return $"{title}\n[color={SolverUiTokens.Palette.DangerHex}]{EscapeRichText(exception.Message)}[/color]" +
                   FormatBugReportGuidanceSuffix();
        }

        return FormatIncompatibleModFailure(incompatible);
    }

    private static string FormatIncompatibleModFailure(IncompatibleGameplayModException incompatible)
        => $"[color={SolverUiTokens.Palette.DangerHex}]" +
           SolverText.Format($"求解器暂未适配此内容性 Mod：{EscapeRichText(incompatible.PlayerFacingModName)}，无法求解。") + "[/color]";

    internal static string FormatSearchFailureForTesting(
        Exception exception,
        bool parallelSearchWasEnabled)
        => FormatSearchFailure(exception, parallelSearchWasEnabled);

    private static string EscapeRichText(string value)
        => value.Replace('[', '［').Replace(']', '］');

    private static string FormatRelicTargetsSummary(IReadOnlyList<RelicCounterTarget> targets)
    {
        if (targets.Count == 0)
            return "-";
        return string.Join(",", targets.Select(target =>
            target.Minimum == target.Maximum
                ? $"{target.Id}:{target.Minimum}/{target.HpAllowance}hp/p{target.Priority}"
                : $"{target.Id}:{target.Minimum}-{target.Maximum}/{target.HpAllowance}hp/p{target.Priority}"));
    }

    private static string FormatGrowthTargetsSummary(GrowthOpportunityTargets targets, GrowthValues budgets)
    {
        if (!targets.HasTargets)
            return "-";
        List<string> parts = [];
        foreach (GrowthSource source in Enum.GetValues<GrowthSource>())
        {
            int required = targets.RequiredRewards.Get(source);
            if (required > 0)
                parts.Add($"{source}:{required}/{budgets.Get(source)}hp");
        }
        foreach (KeyValuePair<string, int> entry in targets.RequiredRewards.Extras.Entries)
        {
            if (entry.Value > 0)
                parts.Add($"{entry.Key}:{entry.Value}/{budgets.Extras.Get(entry.Key)}hp");
        }
        foreach (GrowthOpportunityUnboundedSource unbounded in targets.UnboundedSources)
        {
            int budget = Enum.TryParse<GrowthSource>(unbounded.SourceId, out GrowthSource builtIn)
                ? budgets.Get(builtIn)
                : budgets.Extras.Get(unbounded.SourceId);
            string reason = unbounded.Reason.Replace(' ', '_');
            parts.Add($"{unbounded.SourceId}:unbounded({reason})/{budget}hp");
        }
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }

    public static void RequestDeploy(NGame host, CombatState state)
    {
        AssertMainThread();
        SolverDispatcher.Ensure(host);
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] DEPLOY_REJECT reason=already_deploying");
            return;
        }
        if (_combat.RouteFrozen && !CanExecuteCurrentTurn)
        {
            Entry.Logger.Info("[CombatSolver/Test] DEPLOY_REJECT reason=frozen_route_outdated");
            ShowRetainedOrManualReady(host);
            return;
        }
        _combat.AutomaticSearchPaused = false;
        _combat.AutomaticSearchPausedTurn = null;
        ResetFullAutoDriftReplanState();
        if (PlayerTurnSetupCoordinator.TryContinuePlannedChoice(
                host,
                state,
                deployAfterSetup: true))
        {
            Entry.Logger.Info("[CombatSolver/Test] DEPLOY_WAIT reason=turn_setup_choice");
            return;
        }
        Player? turnStartPlayer = LocalContext.GetMe(state);
        if (state.CurrentSide == CombatSide.Player
            && turnStartPlayer?.PlayerCombatState?.Phase == PlayerTurnPhase.Start)
        {
            _combat.DeployAfterTurnSetupTurn = turnStartPlayer.PlayerCombatState.TurnNumber;
            Entry.Logger.Info("[CombatSolver/Test] DEPLOY_WAIT reason=turn_setup_pending");
            return;
        }
        if (!CanSolve(state, out string rejection))
        {
            SolverOverlay.Show(host, $"[b]战斗路线求解器[/b]\n{rejection}");
            Entry.Logger.Info($"[CombatSolver/Test] DEPLOY_REJECT reason={rejection}");
            return;
        }

        LiveCombatStamp current = LiveCombatStamp.Capture(state);
        if (_combat.LatestResult != null && _combat.LatestStamp == current)
        {
            StartDeployment(host, state, _combat.LatestResult);
            return;
        }

        if (_search is { } search
            && ReferenceEquals(search.State, state)
            && search.Stamp == current)
        {
            search.DeployWhenReady = true;
            Player player = LocalContext.GetMe(state)!;
            SolverOverlay.ShowSearching(
                host,
                player.PlayerCombatState!.TurnNumber,
                deployWhenReady: true,
                _combat.ReviewedWorldlinesTotal,
                search.PotionRewardOutlook,
                search.WorldlineInput?.Damage ?? BattleDamageTracker.Observe(state));
            Entry.Logger.Info($"[CombatSolver/Test] DEPLOY_WAIT generation={search.Generation}");
            return;
        }

        if ((_combat.LatestResult != null || _search != null) && _combat.LatestStamp != current)
            MarkManualControlObserved("deploy_after_live_state_change");

        RequestSearch(host, state, SearchReason.Deploy, deployWhenReady: true);
    }

    public static void SetFullAuto(NGame host, CombatState state, bool enabled)
    {
        AssertMainThread();
        SolverDispatcher.Ensure(host);
        ResetFullAutoDriftReplanState();
        LastFullAutoPausedForConsecutiveDriftForTesting = false;
        if (!enabled)
        {
            _combat.FullAutoEnabled = false;
            Entry.Logger.Info("[CombatSolver/Test] FULL_AUTO enabled=false reason=user");
            SolverOverlay.RefreshControls();
            return;
        }

        _combat.RouteFrozen = false;

        if (_combat.AutomaticSearchPaused)
        {
            _combat.AutomaticSearchPaused = false;
            _combat.AutomaticSearchPausedTurn = null;
            Entry.Logger.Info("[CombatSolver/Test] AUTOMATIC_SEARCH_RESUMED reason=explicit_full_auto");
        }

        if (PlayerTurnSetupCoordinator.CanTakeOverTurnSetup(state))
        {
            _combat.FullAutoEnabled = true;
            Entry.Logger.Info(
                $"[CombatSolver/Test] FULL_AUTO enabled=true reason=turn_setup_takeover " +
                $"stop_on_combat_end={_stopFullAutoOnCombatEnd} " +
                $"stop_on_death_turn={_stopFullAutoOnDeathTurn} " +
                $"stop_on_worse_recalculation={_stopFullAutoOnWorseRecalculation}");
            SolverOverlay.RefreshControls();
            if (!PlayerTurnSetupCoordinator.TryContinuePlannedChoice(
                    host,
                    state,
                    deployAfterSetup: false))
            {
                InvalidOperationException failure = new("回合开始选牌页在全自动接管时失去活动状态。");
                _ = RecordTurnSetupFailure(
                    state,
                    Volatile.Read(ref _combatLifecycleGeneration),
                    failure);
                throw failure;
            }
            return;
        }

        if (!CanSolve(state, out string rejection))
        {
            SolverOverlay.Show(host, $"[b]战斗路线求解器[/b]\n{rejection}");
            Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_REJECT reason={rejection}");
            return;
        }

        int currentTurn = LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber ?? 0;
        if (currentTurn > 1 && _combat.LastSolverDeployedTurn != currentTurn - 1)
            MarkManualControlObserved("full_auto_after_manual_turn");

        _combat.FullAutoEnabled = true;
        Entry.Logger.Info(
            $"[CombatSolver/Test] FULL_AUTO enabled=true stop_on_combat_end={_stopFullAutoOnCombatEnd} " +
            $"stop_on_death_turn={_stopFullAutoOnDeathTurn} " +
            $"stop_on_worse_recalculation={_stopFullAutoOnWorseRecalculation}");
        SolverOverlay.RefreshControls();

        LiveCombatStamp current = LiveCombatStamp.Capture(state);
        if (_combat.LatestResult != null && _combat.LatestStamp == current)
        {
            StartFullAutoDeployment(host, state, _combat.LatestResult);
            return;
        }
        if (_search == null && _deployment == null)
            RequestSearch(host, state, SearchReason.FullAuto);
    }

    public static bool PrepareAutomaticSearchForTurn(NGame host, CombatState state)
    {
        AssertMainThread();
        if (CombatShowcaseRuntime.ImportInProgress)
            return false;
        if (_combat.ShowcaseMode)
            return !_combat.AutomaticSearchPaused;
        int turn = LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber ?? -1;
        if (_fullAutoDriftTurn is { } driftTurn && driftTurn != turn)
            ResetFullAutoDriftReplanState();
        if (_combat.AutomaticSearchPaused
            && _combat.AutomaticSearchPausedTurn is { } stoppedTurn
            && stoppedTurn != turn)
        {
            _combat.AutomaticSearchPaused = false;
            _combat.AutomaticSearchPausedTurn = null;
            Entry.Logger.Info(
                $"[CombatSolver/Test] AUTOMATIC_SEARCH_STOP_CLEARED stopped_turn={stoppedTurn} current_turn={turn}");
        }
        if (!ShouldAutomaticallySearchNextTurn)
        {
            ShowRetainedOrManualReady(host);
            return false;
        }
        if (_combat.AutomaticSearchPaused)
        {
            SolverOverlay.ShowSearchStopped(host);
            return false;
        }
        return true;
    }

    public static void SetAutomaticCalculationEnabled(bool enabled, bool persist = true)
    {
        AssertMainThread();
        if (persist)
        {
            SolverSettings.Update(SolverSettings.Current with
            {
                AutomaticCalculationEnabled = enabled,
            });
        }
        Entry.Logger.Info(
            $"[CombatSolver/Test] AUTOMATIC_CALCULATION enabled={enabled.ToString().ToLowerInvariant()}");
        SolverOverlay.RefreshControls();

        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
            return;
        if (!enabled)
        {
            if (!IsSearching && !IsDeploying && !FullAutoEnabled)
                ShowRetainedOrManualReady(host);
            return;
        }
        if (!_combat.RouteFrozen
            && !_combat.AutomaticSearchPaused
            && !IsSearching
            && !IsDeploying
            && UnattendedTestRunner.AutomaticTurnSearchEnabled
            && CanSolve(state, out _))
        {
            RequestSearch(host, state, SearchReason.AutoTurnStart);
        }
    }

    public static void SetSolverDisabled(bool disabled, bool persist = true)
    {
        AssertMainThread();
        _solverDisabled = disabled;
        RunStatistics.SettingsChanged();
        if (persist)
            SolverSettings.Update(SolverSettings.Current with { SolverDisabled = disabled });

        Entry.Logger.Info($"[CombatSolver/Test] SOLVER_DISABLED disabled={disabled}");
        if (disabled)
        {
            bool controllerSearchCanceled = _search != null || _deferredSearchCts != null;
            PlayerTurnSetupCoordinator.CancelForSolverDisabled();
            CancelDeferredSearch();
            CancelSearch();
            if (controllerSearchCanceled)
                SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Canceled);
            CancelDeployment();
            _combat.FullAutoEnabled = false;
            ResetFullAutoDriftReplanState();
            _combat.State = null;
            _combat.LatestResult = null;
            _combat.LatestStamp = null;
            _combat.ContinuationSource = null;
            _combat.PendingCompleteProjectionBaseline = null;
            if (NGame.Instance is { } host)
                SolverOverlay.ShowDisabled(host);
            else
                SolverOverlay.RefreshControls();
            return;
        }

        SolverOverlay.RefreshControls();
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        NGame? game = NGame.Instance;
        if (game != null
            && state != null
            && UnattendedTestRunner.AutomaticTurnSearchEnabled
            && AutomaticCalculationEnabled
            && CanSolve(state, out _))
        {
            RequestSearch(game, state, SearchReason.AutoTurnStart);
        }
    }

    public static void StopSearchByUser(NGame host)
    {
        AssertMainThread();
        if (!IsSearching)
            return;

        bool controllerSearchCanceled = _search != null || _deferredSearchCts != null;
        int? generation = _search?.Generation;
        _combat.FullAutoEnabled = false;
        ResetFullAutoDriftReplanState();
        _combat.AutomaticSearchPaused = true;
        _combat.AutomaticSearchPausedTurn = LocalContext.GetMe(
            CombatManager.Instance.DebugOnlyGetState())?.PlayerCombatState?.TurnNumber;
        CancelDeferredSearch();
        bool stoppingControllerAtCandidate = _search is { } search
            && search.Interaction.RenderedRouteAdoptionSeed is { } seed
            && search.Interaction.RequestAdoptRoute(seed, stopAfterResult: true);
        bool stoppingSetupAtCandidate = _search == null
            && PlayerTurnSetupCoordinator.TryStopSearchAtCurrentRoute();
        bool stoppingAtCandidate = stoppingControllerAtCandidate || stoppingSetupAtCandidate;
        bool stoppingRustForBest = false;
        if (!stoppingAtCandidate)
        {
            if (_search is { } activeRustSearch && activeRustSearch.IsRustKernelActive)
            {
                activeRustSearch.MarkStoppedByUser();
                activeRustSearch.Cancellation.Cancel();
                stoppingRustForBest = true;
            }
            else
            {
                if (_search is { PreliminaryResult: { } preliminary, Stamp: var stamp, Interaction: var interaction } stoppedSearch)
                {
                    interaction.PreserveStoppedResult(
                        preliminary,
                        stamp,
                        stoppedSearch.RootCaptureInputSequence);
                    _combat.StoppedSearch = interaction;
                }
                CancelSearch();
            }
        }
        bool stoppedTurnSetupSearch = stoppingSetupAtCandidate
            || (!stoppingAtCandidate && !stoppingRustForBest && PlayerTurnSetupCoordinator.StopSearchByUser());
        if (!stoppingAtCandidate && !stoppingRustForBest && (controllerSearchCanceled || stoppedTurnSetupSearch))
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Canceled);
        _combat.PendingCompleteProjectionBaseline = null;
        SolverOverlay.ShowSearchStopped(host);
        Entry.Logger.Info(
            $"[CombatSolver/Test] SEARCH_STOPPED_BY_USER generation={generation?.ToString() ?? "-"} " +
            $"turn_setup={stoppedTurnSetupSearch.ToString().ToLowerInvariant()} " +
            $"candidate_preserved={(stoppingAtCandidate || stoppingRustForBest).ToString().ToLowerInvariant()} automatic_search_paused=true");
    }

    public static void ApplyCurrentTurn()
    {
        AssertMainThread();
        _combat.AutomaticSearchPaused = false;
        _combat.AutomaticSearchPausedTurn = null;
        _combat.FullAutoEnabled = false;
        ResetFullAutoDriftReplanState();
        if (_search is not { } search)
        {
            PlayerTurnSetupCoordinator.ApplyCurrentTurn();
            return;
        }
        if (search.Interaction.CurrentTakeoverRequest != null
            || Volatile.Read(ref search.Interaction.Progress)?.CurrentTurnPreview == null)
        {
            return;
        }

        search.DeployWhenReady = true;
        if (!search.Interaction.RequestApplyCurrentTurn())
            return;
        SolverOverlay.RefreshControls();
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=apply_current_turn");
    }

    public static void AdoptCurrentRoute()
    {
        AssertMainThread();
        _combat.AutomaticSearchPaused = false;
        _combat.AutomaticSearchPausedTurn = null;
        ResetFullAutoDriftReplanState();
        if (_search is not { } search)
        {
            if (TryAdoptStoppedRoute())
                return;
            PlayerTurnSetupCoordinator.AdoptCurrentRoute();
            return;
        }
        if (search.Cancellation.IsCancellationRequested)
            return;
        SolverRouteAdoptionSeed? seed = search.Interaction.RenderedRouteAdoptionSeed;
        if (seed == null || !search.Interaction.RequestAdoptRoute(seed))
            return;
        SolverOverlay.RefreshControls();
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_ACTION action=adopt_current_route " +
            $"candidate_version={seed.CandidateVersion}");
    }

    public static void SetStopFullAutoOnCombatEnd(bool enabled, bool persist = true)
    {
        AssertMainThread();
        _stopFullAutoOnCombatEnd = enabled;
        if (persist)
            SolverSettings.Update(SolverSettings.Current with { StopFullAutoOnCombatEnd = enabled });
        Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_COMBAT_END_STOP enabled={enabled}");
        SolverOverlay.RefreshControls();
    }

    public static void SetStopFullAutoOnDeathTurn(bool enabled, bool persist = true)
    {
        AssertMainThread();
        _stopFullAutoOnDeathTurn = enabled;
        if (persist)
            SolverSettings.Update(SolverSettings.Current with { StopFullAutoOnDeathTurn = enabled });
        Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_DEATH_TURN_STOP enabled={enabled}");
        SolverOverlay.RefreshControls();
    }

    public static void SetStopFullAutoOnWorseRecalculation(bool enabled, bool persist = true)
    {
        AssertMainThread();
        _stopFullAutoOnWorseRecalculation = enabled;
        if (persist)
        {
            SolverSettings.Update(SolverSettings.Current with
            {
                StopFullAutoOnWorseRecalculation = enabled,
            });
        }
        Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_WORSE_RECALCULATION_STOP enabled={enabled}");
        SolverOverlay.RefreshControls();
    }

    public static void SetTheftPolicy(NGame host, CombatState state, SolverTheftPolicy policy)
    {
        AssertMainThread();
        if (!TheftEncounterStrategy.IsApplicable(state))
            throw new InvalidOperationException("当前战斗不支持偷窃路线策略。");
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] THEFT_POLICY_REJECT reason=deploying");
            return;
        }
        if (_combat.TheftPolicy == policy)
            return;

        SolverTheftPolicy? previous = _combat.TheftPolicy;
        _combat.TheftPolicy = policy;
        InvalidateStaleRouteCandidatesForPolicyChange();
        Entry.Logger.Info(
            $"[CombatSolver/Test] THEFT_POLICY_CHANGED previous={previous?.ToString() ?? "-"} current={policy}");
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            Entry.Logger.Info("[CombatSolver/Test] THEFT_POLICY_RECALCULATION_SKIPPED reason=automatic_calculation_inactive");
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static PotionStrategySnapshot CapturePotionStrategy(
        CombatState state,
        SolverPotionPolicy defaultPolicy,
        PotionHpThresholds? thresholds = null)
    {
        AssertMainThread();
        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("当前战斗找不到本地玩家。");
        List<PotionSlotDirective> directives = [];
        foreach (PersistedPotionDirective persisted in SolverSettings.Current.PotionDirectives)
        {
            PotionModel? potion = GetPotionAtExistingSlot(player, persisted.Slot);
            if (potion != null
                && string.Equals(potion.Id.Entry, persisted.PotionId, StringComparison.Ordinal))
            {
                directives.Add(new PotionSlotDirective(
                    persisted.Slot,
                    persisted.PotionId,
                    persisted.Directive));
            }
        }
        return new PotionStrategySnapshot(defaultPolicy, directives)
        {
            Thresholds = thresholds ?? SolverSettings.ResolvePotionThresholds(SolverSettings.Current),
        };
    }

    internal static SolverPotionDirective ResolvePotionDirective(
        CombatState state,
        int slot,
        string potionId)
        => SolverSettings.ResolvePotionDirective(slot, potionId);

    internal static void SetBrightestFlameLimit(NGame host, CombatState state, int? limit)
    {
        AssertMainThread();
        if (_deployment != null || SolverSettings.Current.BrightestFlameMaxHpLossLimit == limit)
            return;
        SolverSettings.Update(SolverSettings.Current with { BrightestFlameMaxHpLossLimit = limit });
        InvalidateStaleRouteCandidatesForPolicyChange();
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        RequestSearch(host, state, SearchReason.Manual);
        SolverOverlay.RefreshControls();
    }

    internal static void SetGrowthPolicy(NGame host, CombatState state, GrowthValues budgets)
    {
        AssertMainThread();
        if (_deployment != null)
            return;
        SolverSettingsData current = SolverSettings.Current;
        if (current.GrowthBudgets == budgets)
            return;
        SolverSettings.Update(current with { GrowthBudgets = budgets });
        InvalidateStaleRouteCandidatesForPolicyChange();
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        SolverOverlay.RefreshControls();
        if (!_combat.AutomaticSearchPaused && AutomaticCalculationEnabled)
            RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetRelicCounterPolicy(NGame host, CombatState state, bool enabled, RelicCounterRule[] rules)
    {
        AssertMainThread();
        if (_deployment != null) return;
        var copied = RelicCounterPolicy.ValidateAndCopy(rules);
        var current = SolverSettings.Current;
        if (current.RelicStrategyEnabled == enabled && current.RelicCounterRules.SequenceEqual(copied)) return;
        SolverSettings.Update(current with { RelicStrategyEnabled = enabled, RelicCounterRules = copied });
        InvalidateStaleRouteCandidatesForPolicyChange();
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        SolverOverlay.RefreshControls();
        if (!_combat.AutomaticSearchPaused && AutomaticCalculationEnabled)
            RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetIgnoreLongTermRewards(NGame host, CombatState state, bool ignore)
    {
        AssertMainThread();
        if (_deployment != null)
            return;
        SolverSettingsData current = SolverSettings.Current;
        if (current.IgnoreLongTermRewards == ignore)
            return;
        SolverSettings.Update(current with { IgnoreLongTermRewards = ignore });
        InvalidateStaleRouteCandidatesForPolicyChange();
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        SolverOverlay.RefreshControls();
        if (!_combat.AutomaticSearchPaused && AutomaticCalculationEnabled)
            RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetPotionDirective(
        NGame host,
        CombatState state,
        int slot,
        string potionId,
        SolverPotionDirective directive)
    {
        AssertMainThread();
        if (!Enum.IsDefined(directive))
            throw new ArgumentOutOfRangeException(nameof(directive));
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_DIRECTIVE_REJECT reason=deploying");
            return;
        }
        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("当前战斗找不到本地玩家。");
        PotionModel potion = player.GetPotionAtSlotIndex(slot)
            ?? throw new InvalidOperationException($"药水槽位 {slot} 为空。");
        if (!string.Equals(potion.Id.Entry, potionId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"药水槽位 {slot} 为 {potion.Id.Entry}，预期 {potionId}。");
        }

        if (SolverSettings.ResolvePotionDirective(slot, potionId) == directive)
            return;
        SolverSettings.Update(SolverSettings.ApplyPotionDirective(
            SolverSettings.Current,
            slot,
            potionId,
            directive));
        InvalidateStaleRouteCandidatesForPolicyChange();
        Entry.Logger.Info(
            $"[CombatSolver/Test] POTION_DIRECTIVE_CHANGED slot={slot} potion={potionId} directive={directive}");
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_DIRECTIVE_RECALCULATION_SKIPPED reason=automatic_calculation_inactive");
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetPotionRewardPrediction(NGame host, CombatState state, bool enabled)
    {
        AssertMainThread();
        if (SolverSettings.Current.PredictPotionReward == enabled)
            return;
        SolverSettings.Update(SolverSettings.Current with { PredictPotionReward = enabled });
        if (_deployment != null)
        {
            _combat.ContinuationSource = null;
            _combat.PendingCompleteProjectionBaseline = null;
            return;
        }
        InvalidateStaleRouteCandidatesForPolicyChange();
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            SolverOverlay.ShowPotionRewardSettingChanged(host);
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetPotionPreset(
        NGame host,
        CombatState state,
        PotionStrategyPreset preset)
    {
        AssertMainThread();
        if (!Enum.IsDefined(preset))
            throw new ArgumentOutOfRangeException(nameof(preset));
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_PRESET_REJECT reason=deploying");
            return;
        }

        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("当前战斗找不到本地玩家。");
        SolverSettingsData current = SolverSettings.Current;
        PotionStrategySnapshot currentStrategy = CapturePotionStrategy(state, current.PotionPolicy);
        List<PotionSlotDirective> searchable = [];
        for (int slot = 0; slot < player.PotionSlots.Count; slot++)
        {
            PotionModel? potion = player.GetPotionAtSlotIndex(slot);
            if (potion == null)
                continue;
            HotCustomPotionId catalogId = HotPotionCatalog.FindByEntry(potion.Id.Entry);
            if (catalogId == HotCustomPotionId.None || !HotPotionCatalog.Get(catalogId).IsCombatUsable)
                continue;
            searchable.Add(new PotionSlotDirective(
                slot,
                potion.Id.Entry,
                currentStrategy.Resolve(slot, potion.Id.Entry)));
        }
        SolverSettingsData updated = SolverSettings.ApplyPotionPreset(current, searchable, preset);
        if (updated == current)
            return;

        SolverSettings.Update(updated);
        InvalidateStaleRouteCandidatesForPolicyChange();
        Entry.Logger.Info($"[CombatSolver/Test] POTION_PRESET_CHANGED preset={preset} potions={searchable.Count}");
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_PRESET_RECALCULATION_SKIPPED reason=automatic_calculation_inactive");
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetPotionThresholdOverride(
        NGame? host,
        CombatState? state,
        string potionId,
        int? thresholdHp,
        int? defaultThresholdHp = null)
    {
        AssertMainThread();
        if (string.IsNullOrWhiteSpace(potionId))
            throw new ArgumentException("Potion ID must not be empty.", nameof(potionId));
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_THRESHOLD_REJECT reason=deploying");
            return;
        }

        int? normalized = thresholdHp is { } raw
            ? Math.Clamp(raw, PotionHpThresholds.MinValue, PotionHpThresholds.MaxValue)
            : null;
        if (normalized is { } value && defaultThresholdHp is { } defaultValue && value == defaultValue)
            normalized = null;

        SolverSettingsData current = SolverSettings.Current;
        SolverSettingsData updated = SolverSettings.ApplyPotionThresholdOverride(current, potionId, normalized);
        if (ReferenceEquals(updated, current))
            return;

        SolverSettings.Update(updated);
        Entry.Logger.Info(
            $"[CombatSolver/Test] POTION_THRESHOLD_OVERRIDE_CHANGED " +
            $"potion={potionId} value={(normalized?.ToString() ?? "default")}");

        if (host == null || state == null || CombatManager.Instance?.IsInProgress != true)
            return;

        InvalidateStaleRouteCandidatesForPolicyChange();
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_THRESHOLD_RECALCULATION_SKIPPED reason=automatic_calculation_inactive");
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void ResetAllPotionThresholdOverrides(
        NGame? host,
        CombatState? state)
    {
        AssertMainThread();
        if (_deployment != null)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_THRESHOLD_REJECT reason=deploying");
            return;
        }

        SolverSettingsData current = SolverSettings.Current;
        SolverSettingsData updated = SolverSettings.ClearAllPotionThresholdOverrides(current);
        if (ReferenceEquals(updated, current))
            return;

        SolverSettings.Update(updated);
        Entry.Logger.Info("[CombatSolver/Test] POTION_THRESHOLD_OVERRIDES_RESET");

        if (host == null || state == null || CombatManager.Instance?.IsInProgress != true)
            return;

        InvalidateStaleRouteCandidatesForPolicyChange();
        SolverOverlay.RefreshControls();
        if (_combat.AutomaticSearchPaused || !AutomaticCalculationEnabled)
        {
            Entry.Logger.Info("[CombatSolver/Test] POTION_THRESHOLD_RECALCULATION_SKIPPED reason=automatic_calculation_inactive");
            return;
        }
        RequestSearch(host, state, SearchReason.Manual);
    }

    internal static void SetPotionDirectiveForTesting(
        CombatState state,
        int slot,
        string potionId,
        SolverPotionDirective directive)
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("药水策略测试覆盖只能在无人测试中使用。");
        PotionModel potion = LocalContext.GetMe(state)?.GetPotionAtSlotIndex(slot)
            ?? throw new InvalidOperationException($"测试药水槽位 {slot} 为空。");
        if (!string.Equals(potion.Id.Entry, potionId, StringComparison.Ordinal))
            throw new InvalidOperationException($"测试药水槽位 {slot} 与 {potionId} 不一致。");
        SolverSettings.ApplyForTesting(SolverSettings.ApplyPotionDirective(
            SolverSettings.Current,
            slot,
            potionId,
            directive));
    }

    private static void ReconcilePersistedPotionDirectives(CombatState state)
    {
        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("当前战斗找不到本地玩家。");
        SolverSettingsData settings = SolverSettings.Current;
        PersistedPotionDirective[] retained = settings.PotionDirectives
            .Where(directive =>
            {
                PotionModel? potion = GetPotionAtExistingSlot(player, directive.Slot);
                return potion != null
                    && string.Equals(potion.Id.Entry, directive.PotionId, StringComparison.Ordinal);
            })
            .ToArray();
        if (retained.Length == settings.PotionDirectives.Length)
            return;
        SolverSettings.Update(settings with { PotionDirectives = retained });
        Entry.Logger.Info(
            $"[CombatSolver/Test] POTION_DIRECTIVES_RECONCILED " +
            $"previous={settings.PotionDirectives.Length} current={retained.Length}");
    }

    private static PotionModel? GetPotionAtExistingSlot(Player player, int slot)
        => slot >= 0 && slot < player.PotionSlots.Count
            ? player.PotionSlots[slot]
            : null;

    internal static SolverTheftPolicy? ResolveTheftPolicy(CombatState state)
        => TheftEncounterStrategy.IsApplicable(state)
            ? _combat.TheftPolicy ?? SolverTheftPolicy.PreserveResources
            : null;

    internal static void SetTheftPolicyForTesting(CombatState state, SolverTheftPolicy policy)
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("偷窃策略测试覆盖只能在无人测试中使用。");
        if (!TheftEncounterStrategy.IsApplicable(state))
            throw new InvalidOperationException("测试战斗不是偷窃资源战斗。");
        _combat.TheftPolicy = policy;
        Entry.Logger.Info($"[CombatSolver/Test] THEFT_POLICY_TEST_OVERRIDE policy={policy}");
        SolverOverlay.RefreshControls();
    }

    public static void Reset(string reason = "unspecified")
    {
        AssertMainThread();
        ResetCore(reason);
    }

    private static void ResetCore(string reason)
    {
        Interlocked.Increment(ref _combatLifecycleGeneration);
        bool deferredSearchCanceled = _deferredSearchCts != null;
        CancelDeferredSearch();
        Task deferredSearchRelease = DrainDeferredSearchReleases();
        Task combatDeferredRelease = CancelAndDrainCombatDeferredOperations();
        bool searchCanceled = deferredSearchCanceled
            || _search != null
            || PlayerTurnSetupCoordinator.IsSearching;
        Task turnSetupRelease = PlayerTurnSetupCoordinator.Reset(reason);
        Task forensicCaptureRelease = CombatBugReportExporter.CompleteCombat(
            reason,
            CurrentResultForBugReport,
            DescribeReplanAudit());
        bool hadState = _search != null
            || _deployment != null
            || _combat.State != null
            || _combat.LatestResult != null
            || SolverOverlay.IsVisible;
        if (_combat.SearchesStarted > 0 || _combat.ContinuationsReused > 0)
            Entry.Logger.Info($"[CombatSolver/Test] REPLAN_SUMMARY reason={reason} {DescribeReplanCounts()}");
        _lastBugReportClassification = CaptureBugReportClassification();
        _lastCombatExecutionStats = CaptureCombatExecutionStats();
        _lastReplanAudit = DescribeReplanAudit();
        CancelSearch();
        Task searchReferenceRelease = DrainSearchReferenceReleases();
        if (searchCanceled)
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Canceled);
        CancelDeployment();
        Task deploymentReferenceRelease = DrainDeploymentReferenceReleases();
        bool combatWonObserved = _combat.CombatWonObserved;
        _combat.Worldline.Dispose();
        _combat = new SolverCombatSession();
        _combatSolverDeploysCompleted = 0;
        _combatSolverActionCount = 0;
        _combatPlayerActionCount = 0;
        _combatSystemActionCount = 0;
        _combatSawRustSuccess = false;
        _combatSawRustFallback = false;
        _combatSawCSharpSearch = false;
        _liveLastStopReason = null;
        if (ShouldEmitLiveSearchProgress()
            || !string.Equals(CombatSolver.Api.LiveAutoPilotApi.CaptureLiveSearchProgress().State, "idle", StringComparison.Ordinal))
        {
            CombatSolver.Api.LiveAutoPilotApi.PublishLiveSearchProgress(
                CombatSolver.Api.LiveAutoPilotApi.CreateIdleSnapshot(
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
        ResetFullAutoDriftReplanState();
        LastFullAutoStoppedForWorseRecalculationForTesting = false;
        LastFullAutoStoppedAtLiveRiskForTesting = false;
        LastFullAutoPausedForConsecutiveDriftForTesting = false;
        LastSearchFailureForTesting = null;
        BattleDamageTracker.Reset();
        InCombatSolverBackendState.ResetForCombat(_nextSearchGeneration + 1);
        SolverOverlay.Hide();
        // 战斗重置隐藏界面，并登记下一个可操作边界的初始化请求。
        SolverOverlay.MarkInitializationPending();
        if (string.Equals(reason, "combat_ended", StringComparison.Ordinal)
            && CombatBugReportExporter.SelectedWorldline is { } postCombatWorldline
            && (combatWonObserved || postCombatWorldline.Kind == WorldlineWitnessKind.CombatVictory))
        {
            SolverOverlay.PreservePostCombatWorldlineBanner(NGame.Instance, postCombatWorldline, combatWonObserved);
        }
        else if (string.Equals(reason, "combat_starting", StringComparison.Ordinal))
        {
            SolverOverlay.OnCombatStartingForWorldlineBanner();
        }
        else
        {
            SolverOverlay.ClearPostCombatWorldlineBanner();
        }
        Task referenceRelease = Task.WhenAll(
            searchReferenceRelease,
            deploymentReferenceRelease,
            deferredSearchRelease,
            combatDeferredRelease,
            turnSetupRelease,
            forensicCaptureRelease);
        LastCombatReferenceReleaseForTesting = referenceRelease;
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            TaskHelper.RunSafely(UnattendedAsyncActivityTracker.Track(referenceRelease));
        if (hadState)
            Entry.Logger.Info($"[CombatSolver/Test] RESET reason={reason}");
    }

    private static async Task ReleaseSearchSessionAsync(SolverSearchSession? search)
    {
        if (search == null)
            return;
        try
        {
            await search.WorkerCompletion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await search.CallbackCompletion.Task.ConfigureAwait(false);
            search.WorkerCompletion = Task.CompletedTask;
        }
        finally
        {
            DisposeSearchCancellationOnce(search);
            Interlocked.Increment(ref _searchReferenceReleaseCompletedCountForTesting);
        }
    }

    private static void QueueSearchReferenceRelease(SolverSearchSession search)
    {
        if (Interlocked.Exchange(ref search.ReferenceReleaseState, 1) != 0)
            return;
        PendingSearchReferenceReleases.RemoveAll(static task => task.IsCompleted);
        Interlocked.Increment(ref _searchReferenceReleaseScheduledCountForTesting);
        PendingSearchReferenceReleases.Add(ReleaseSearchSessionAsync(search));
    }

    private static Task DrainSearchReferenceReleases()
    {
        if (PendingSearchReferenceReleases.Count == 0)
            return Task.CompletedTask;
        Task[] releases = [.. PendingSearchReferenceReleases];
        PendingSearchReferenceReleases.Clear();
        return Task.WhenAll(releases);
    }

    private static void DisposeSearchCancellationOnce(SolverSearchSession search)
    {
        if (Interlocked.Exchange(ref search.CancellationDisposeState, 1) != 0)
            return;
        search.Cancellation.Dispose();
        Interlocked.Increment(ref _searchCtsDisposeCountForTesting);
    }

    internal static void SimulateDeploymentCompletionForTesting(NGame host, CombatState state)
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive
            || !ReferenceEquals(_combat.State, state)
            || _combat.LatestResult is not { } result
            || _combat.LatestStamp != LiveCombatStamp.Capture(state))
        {
            throw new InvalidOperationException("无人测试无法模拟消费当前就绪路线。");
        }
        int actionCount = result.BestNode.Actions.Count(action =>
            action.Turn == result.StartTurnNumber && action.IsExecutable);
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        SolverOverlay.ShowDeploymentComplete(
            host,
            result.StartTurnNumber,
            actionCount,
            endedTurn: true);
    }

    internal static void ReleaseUnattendedResultReferencesForTesting()
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive)
        {
            throw new InvalidOperationException(
                "无人测试结果引用只能在活动请求的最终清理阶段释放。");
        }
        // Executor assertions intentionally inspect the final result after combat teardown.
        // Release it once those assertions are finished and before the protocol's reuse Gen2;
        // IntentForecast can otherwise retain live creatures and move states from the old fight.
        LastCompletedResultForTesting = null;
        LastTurnSetupResultForTesting = null;
        LastSearchFailureForTesting = null;
    }

    public static void MonitorCombatPresence()
    {
        AssertMainThread();
        CombatState? current = CombatManager.Instance.DebugOnlyGetState();
        if (!CombatManager.Instance.IsInProgress || current == null)
        {
            if (_combat.State != null || SolverOverlay.IsVisible)
                Reset("combat_inactive");
            return;
        }

        if (_combat.State != null && !ReferenceEquals(current, _combat.State))
        {
            BeginCombat(current);
        }
        BattleDamageTracker.Observe(current);
        // SL may replace the combat after TurnStarted. Reattach at the playable boundary.
        // 初始化请求独立于用户通过 Ctrl+F9 选择的可见性。
        if (SolverOverlay.InitializationPending && !IsSearching && !IsDeploying
            && !PendingCombatDeferredOperations.Any(task => !task.IsCompleted)
            && !PlayerTurnSetupCoordinator.IsManaging(current)
            && current.Players.Count == 1
            && LocalContext.GetMe(current)?.PlayerCombatState?.Phase == PlayerTurnPhase.Play
            && NGame.Instance is { } host)
        {
            _combat.State = current;
            if (_solverDisabled)
                SolverOverlay.ShowDisabled(host);
            else if (_combat.AutomaticSearchPaused)
                SolverOverlay.ShowSearchStopped(host);
            else if (!ShouldAutomaticallySearchNextTurn || !UnattendedTestRunner.AutomaticTurnSearchEnabled)
                ShowRetainedOrManualReady(host);
            else if (CanSolve(current, out _))
                RequestSearch(host, current, SearchReason.AutoTurnStart);
        }
        if (!IsSearching && !IsDeploying && !ShouldAutomaticallySearchNextTurn
            && NGame.Instance is { } retainedHost)
        {
            RefreshRetainedRouteAtPlayableTurn(retainedHost, current);
            if (HasRetainedRoute && SolverOverlay.IsVisible
                && System.Environment.TickCount64 >= _combat.NextRetainedValidityCheckAt)
            {
                _combat.NextRetainedValidityCheckAt = System.Environment.TickCount64 + 200;
                bool routeCurrent = CanExecuteCurrentTurn;
                if (_combat.RetainedRouteWasCurrent != routeCurrent)
                {
                    _combat.RetainedRouteWasCurrent = routeCurrent;
                    SolverOverlay.RefreshControls();
                }
            }
        }
    }

    private static void ShowRetainedOrManualReady(NGame host)
    {
        if (CurrentResultForBugReport is { } result)
        {
            SolverOverlay.ShowResult(host, SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                result, UnexpectedReplanCount > 0, _combat.ReviewedWorldlinesTotal));
            SolverOverlay.ShowRetainedRoute(host);
        }
        else
            SolverOverlay.ShowManualCalculationReady(host, HasCalculatedThisCombat);
    }

    private static void RefreshRetainedRouteAtPlayableTurn(NGame host, CombatState state)
    {
        if (LocalContext.GetMe(state)?.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } phase
            || _combat.RetainedRouteCheckedTurn == phase.TurnNumber
            || CombatManager.Instance.PlayerActionsDisabled
            || RunManager.Instance.ActionExecutor.CurrentlyRunningAction != null
            || !RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompleted)
            return;
        _combat.RetainedRouteCheckedTurn = phase.TurnNumber;
        if (_combat.ContinuationSource is { } source
            && source.StartTurnNumber < phase.TurnNumber
            && source.TryCreateContinuation(
                ContinuationStamp.CaptureLive(state),
                LocalContext.GetMe(state)!.Creature.CurrentHp,
                BattleDamageTracker.Observe(state),
                out SolverResult? reused))
        {
            _combat.LatestResult = reused;
            _combat.LatestStamp = LiveCombatStamp.Capture(state);
            _combat.Divergence.RecordValidatedRoute(_combat.Divergence.CurrentInputSequence);
            _combat.ContinuationsReused++;
            BattleDamageTracker.RegisterPlan(state, reused!);
            SolverOverlay.ShowResult(host, SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                reused!, UnexpectedReplanCount > 0, _combat.ReviewedWorldlinesTotal));
            if (_combat.RouteFrozen)
                SolverOverlay.ShowRetainedRoute(host);
            Entry.Logger.Info($"[CombatSolver/Test] RETAINED_ROUTE_REUSED turn={phase.TurnNumber} search=false");
        }
        else if (HasRetainedRoute)
        {
            ShowRetainedOrManualReady(host);
            Entry.Logger.Info($"[CombatSolver/Test] RETAINED_ROUTE_REFERENCE turn={phase.TurnNumber} search=false");
        }
    }

    public static void RefreshSearchProgress()
    {
        AssertMainThread();
        if (_search is not { } search || !SolverOverlay.IsVisible
            || search.Cancellation.IsCancellationRequested
            || !search.Interaction.TryCreateDisplayProgress(
                System.Environment.TickCount64,
                out SolverProgress progress))
        {
            return;
        }
        SolverOverlaySnapshot? preview = progress.SpeculativeRoutePreview is { } speculative
            ? SolverOverlaySnapshot.CaptureSpeculativeRoute(speculative)
            : progress.CurrentTurnPreview is { } currentTurn
                ? SolverOverlaySnapshot.CaptureCurrentTurn(currentTurn)
                : null;
        search.Interaction.RenderedRouteAdoptionSeed = progress.SpeculativeRoutePreview == null
            ? null
            : progress.RouteAdoptionSeed;
        SolverOverlay.ShowProgress(
            progress,
            search.DeployWhenReady,
            _combat.ReviewedWorldlinesTotal,
            preview);
        SolverOverlay.RefreshControls();
    }

    public static void ObserveMainThreadFrameGap(TimeSpan gap)
    {
        AssertMainThread();
        double milliseconds = gap.TotalMilliseconds;
        SolverSearchSession? search = _search;
        if (search == null)
            return;
        search.ObserveFrame(milliseconds);
        if (milliseconds >= 100d)
        {
            SolverProgress? progress = Volatile.Read(ref search.Interaction.Progress);
            Entry.Logger.Info(
                $"[CombatSolver/Test] MAIN_THREAD_LONG_FRAME gap_ms={milliseconds:F1} " +
                $"frame={search.FrameCount} expanded={progress?.ExpandedNodes ?? -1} " +
                $"process_allocated_delta={GC.GetTotalAllocatedBytes(precise: false) - search.ProcessAllocatedBytesAtStart} " +
                $"gc_pause_delta_ms={(GC.GetTotalPauseDuration() - search.ProcessGcPauseAtStart).TotalMilliseconds:F1}");
        }
    }
    private static void PublishSearchProgress(SolverSearchSession search, SolverProgress progress)
    {
        if (!ReferenceEquals(Volatile.Read(ref _search), search))
            return;
        search.Interaction.PublishProgress(progress);
        PublishTurnSetupProgress(search.LiveProgress, progress);
    }

    internal static void PublishTurnSetupProgress(LiveSearchProgressTracker? tracker, SolverProgress progress)
    {
        if (tracker != null
            && ShouldEmitLiveSearchProgress()
            && tracker.TryBuildProgressSnapshot(progress, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out long sequence) is { } snapshot)
        {
            CombatSolver.Api.LiveAutoPilotApi.PublishLiveSearchProgress(snapshot, sequence);
        }
    }

    internal static SolverProgress? CaptureDevelopmentMonitorProgress()
    {
        SolverSearchSession? search = Volatile.Read(ref _search);
        return search == null ? null : Volatile.Read(ref search.Interaction.Progress);
    }

    private static string DescribeReplanAudit()
    {
        string differences = _combat.LastContinuationDifferences.Count == 0
            ? "-"
            : string.Join(System.Environment.NewLine, _combat.LastContinuationDifferences);
        return DescribeReplanCounts() +
               System.Environment.NewLine + "last_state_differences=" + differences;
    }

    private static string DescribeReplanCounts()
    {
        string counts = string.Join(' ', Enum.GetValues<ReplanCause>()
            .Select(cause => $"{CauseToken(cause)}={_combat.ReplanCounts.GetValueOrDefault(cause)}"));
        return CombatBugReportDescription.FormatReplanAuditCounts(
            _combat.SearchesStarted,
            _combat.ContinuationsReused,
            _combat.RoutesRestored,
            _combatSolverDeploysCompleted,
            _combatSolverActionCount,
            _combatPlayerActionCount,
            _combatSystemActionCount,
            EngineBackendForBugReport,
            counts,
            ControlModeForBugReport,
            _combat.LastSolverDeployedTurn);
    }

    private static void MarkManualControlObserved(string reason)
    {
        if (_combat.ManualControlObserved)
            return;
        _combat.ManualControlObserved = true;
        Entry.Logger.Info($"[CombatSolver/Test] CONTROL_MODE_CHANGED mode=manual_plus_solver reason={reason}");
    }

    internal static void ObserveCombatInput(string origin)
    {
        if (string.Equals(origin, "solver", StringComparison.Ordinal))
            _combatSolverActionCount++;
        else if (string.Equals(origin, "player", StringComparison.Ordinal))
            _combatPlayerActionCount++;
        else if (string.Equals(origin, "system", StringComparison.Ordinal))
            _combatSystemActionCount++;
        _combat.Divergence.ObserveInput(origin);
        if (string.Equals(origin, "player", StringComparison.Ordinal))
            MarkManualControlObserved(_search != null ? "search_player_input" : "player_input");
        if (_search is not { } search)
            return;
        search.ObserveInput(origin);
        if (!search.PlayerInputObserved)
            return;
        if (search.PreliminaryResult != null && !search.DeployWhenReady && !_combat.FullAutoEnabled)
        {
            int generation = search.Generation;
            CancelSearch();
            Entry.Logger.Info(
                $"[CombatSolver/Test] PRELIMINARY_DEEPENING_CANCELED generation={generation} reason=manual_player_input");
            SolverOverlay.ClearPreliminaryRefiningIndicator();
            SolverOverlay.RefreshControls();
        }
    }

    internal static void RecordWorldlineAction(CombatReplayRecording recording, GameAction action,
        INetAction netAction, string origin, long sequence)
        => _combat.Worldline.RecordAction(recording, action, netAction, origin, sequence);

    internal static void RecordWorldlineChoice(CombatReplayRecording recording,
        NetPlayerChoiceResult result,
        RecordedChoiceContext? context, string origin, long sequence, uint? duringActionId)
        => _combat.Worldline.RecordChoice(recording, result, context, origin, sequence, duringActionId);

    internal static void CaptureWorldlinePreEnd(CombatState state) => _combat.Worldline.CapturePreEnd(state);
    internal static string? WorldlineAnchorCheckpointIdForTesting => _combat.Worldline.AnchorCheckpointId;

    internal static string? CaptureWorldlineSetupRoot(CombatState state, CombatRootSnapshot root)
        => !_combat.ShowcaseMode && _combat.Worldline.CanCaptureSetupRoot(state)
            ? CombatBugReportExporter.RecordCheckpoint(state, "worldline_turn_setup_root", null,
                DescribeReplanAudit(), root.ContinuationStamp.StateText)
            : null;

    internal static void ObserveWorldlineSetupSearch(CombatState state, WorldlineSearchInput input,
        SolverResult result, string? checkpointId)
        => _combat.Worldline.ObserveSearch(state, input, result, checkpointId);

    internal static void ConfirmWorldlineVictory(CombatRoom room)
    {
        _combat.CombatWonObserved = true;
        if (CombatManager.Instance.DebugOnlyGetState() is { } state && ReferenceEquals(state.RunState.CurrentRoom, room))
            _combat.Worldline.ConfirmVictory(state);
    }

    internal static void RecordBetterWorldline()
    {
        _combat.BugReportIssues.Record(CombatBugReportIssueKind.BetterWorldline);
        SolverOverlay.RefreshControls();
    }

    internal static void RecordSearchResultStale(SolverSearchSession search)
        => _combat.BugReportIssues.Record(
            search.PlayerInputObserved
                ? CombatBugReportIssueKind.ManualSearchResultStale
                : CombatBugReportIssueKind.SearchResultStale,
            $"第 {search.StartTurnNumber} 回合");

    internal static string FormatSearchResultStale(bool playerInputObserved)
        => $"[b]{SolverText.Get("战斗路线求解器")}[/b]\n" + (playerInputObserved
            ? SolverText.Get("手动操作改变了战斗状态，已丢弃过期结果，请重新计算。")
            : SolverText.Get("战斗状态在计算期间发生变化，已丢弃过期结果。") +
              FormatBugReportGuidanceSuffix());

    private static string CauseToken(ReplanCause cause)
        => cause switch
        {
            ReplanCause.InitialSearch => "initial_search",
            ReplanCause.StateMismatch => "state_mismatch",
            ReplanCause.ManualDivergence => "manual_divergence",
            ReplanCause.ContinuationMissing => "continuation_missing",
            ReplanCause.DeploymentDrift => "deployment_drift",
            ReplanCause.PlanExhausted => "plan_exhausted",
            ReplanCause.ExplicitRequest => "explicit_request",
            _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null),
        };

    private static void CompleteSearch(
        NGame host,
        SolverSearchSession search,
        Task<SolverResult> task)
    {
        try
        {
            CompleteSearchCore(host, search, task);
        }
        finally
        {
            search.CallbackCompletion.TrySetResult();
            DisposeSearchCancellationOnce(search);
        }
    }

    private static void CompleteSearchCore(
        NGame host,
        SolverSearchSession search,
        Task<SolverResult> task)
    {
        AssertMainThread();
        if (!ReferenceEquals(_search, search))
            return;
        _combat.UploadPolicy.Observe(search.State);
        ObserveBackendTelemetryForBugReport();
        _search = null;
        search.PreliminaryResult = null;
        Volatile.Write(ref search.Interaction.Progress, null);
        int generation = search.Generation;
        Entry.Logger.Info($"[CombatSolver/Test] SEARCH_CALLBACK generation={generation} thread={System.Environment.CurrentManagedThreadId} main_thread={NGame.IsMainThread()}");
        Entry.Logger.Info(
            $"[CombatSolver/Test] MAIN_THREAD_FRAMES generation={generation} frames={search.FrameCount} " +
            $"p95_gap_ms={search.FramePercentile(0.95d):F1} p99_gap_ms={search.FramePercentile(0.99d):F1} " +
            $"max_gap_ms={search.MaxFrameGapMilliseconds:F1} over_33ms={search.FramesOver33Milliseconds} " +
            $"over_50ms={search.FramesOver50Milliseconds} over_100ms={search.FramesOver100Milliseconds}");

        if (task.IsCanceled)
        {
            _combat.PendingCompleteProjectionBaseline = null;
            PublishLiveSearchTerminal(search.LiveProgress, "Canceled", "计算已取消");
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Canceled);
            Entry.Logger.Info($"[CombatSolver/Test] SEARCH_CANCELED generation={generation}");
            return;
        }
        if (task.IsFaulted)
        {
            _combat.PendingCompleteProjectionBaseline = null;
            PublishLiveSearchTerminal(search.LiveProgress, "Failed", "计算失败");
            Exception ex = task.Exception?.GetBaseException() ?? new InvalidOperationException("后台搜索失败但没有异常对象。");
            _combat.BugReportIssues.RecordFailure(CombatBugReportIssueKind.SearchFailure, ex);
            LastSearchFailureForTesting = ex;
            _liveLastStopReason = "search_failure:" + ex.GetType().Name;
            if (ex is PotionPolicyUnsatisfiedException)
            {
                _liveLastStopReason = "potion_policy_unsatisfied";
                _combat.FullAutoEnabled = false;
                ResetFullAutoDriftReplanState();
                SolverOverlay.RefreshControls();
            }
            SolverOverlay.Show(
                host,
                FormatSearchFailure(ex, search.MaxDegreeOfParallelism > 1));
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Failed);
            Entry.Logger.Error($"[CombatSolver/Test] SEARCH_FAILURE generation={generation} exception={ex}");
            return;
        }

        CombatState searchedState = search.State;
        LiveCombatStamp searchedStamp = search.Stamp;
        CombatState? currentState = CombatManager.Instance.DebugOnlyGetState();
        if (!ReferenceEquals(currentState, searchedState)
            || !CanSolve(searchedState, out _)
            || LiveCombatStamp.Capture(searchedState) != searchedStamp)
        {
            RecordSearchResultStale(search);
            ResetFullAutoDriftReplanState();
            _combat.PendingCompleteProjectionBaseline = null;
            _combat.LatestResult = null;
            _combat.LatestStamp = null;
            PublishLiveSearchTerminal(search.LiveProgress, "Stale", "状态已变化");
            SolverOverlay.Show(
                host,
                FormatSearchResultStale(search.PlayerInputObserved));
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Stale);
            Entry.Logger.Info($"[CombatSolver/Test] SEARCH_STALE generation={generation} player_input={search.PlayerInputObserved}");
            return;
        }

        SolverResult result = task.Result;
        if (result.WasRestoredFromCache)
        {
            _combat.SearchesStarted--;
            _combat.RoutesRestored++;
            if (search.ReplanCause is not (ReplanCause.DeploymentDrift or ReplanCause.PlanExhausted))
                _combat.ReplanCounts[search.ReplanCause]--;
            Entry.Logger.Info($"[CombatSolver/Test] ROUTE_CACHE_HIT turn={result.StartTurnNumber} validation=exact_root");
        }
        bool stopped = search.Interaction.StopRequested || search.StoppedByUser;
        bool currentTurnAdopted = result.ResultScope == SolverResultScope.CurrentTurnAdoption;
        bool routeAdopted = result.ResultScope == SolverResultScope.RouteAdoption;
        if (stopped || currentTurnAdopted)
        {
            _combat.PendingCompleteProjectionBaseline = null;
        }
        else
        {
            ApplyProjectionBaselines(result);
        }
        ApplySearchFrameMetrics(result, search);
        RecordReviewedWorldlines(result);
        PublishLiveSearchDone(search.LiveProgress, result);

        if (stopped)
        {
            result.ResultScope = SolverResultScope.RouteAdoption;
            search.Interaction.PreserveStoppedResult(result, searchedStamp, search.RootCaptureInputSequence);
            _combat.StoppedSearch = search.Interaction;
            SolverOverlay.ShowResult(
                host,
                SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                    result,
                    UnexpectedReplanCount > 0,
                    _combat.ReviewedWorldlinesTotal));
            SolverOverlay.ShowSearchStopped(host);
            SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Canceled);
            Entry.Logger.Info(
                $"[CombatSolver/Test] SEARCH_STOPPED_RESULT_PRESERVED generation={generation} " +
                $"actions={result.BestNode.Actions.Count}");
            return;
        }

        _combat.LatestResult = result;
        _combat.LatestStamp = searchedStamp;
        _combat.ContinuationSource = currentTurnAdopted ? null : result;
        _combat.Divergence.RecordValidatedRoute(search.RootCaptureInputSequence);
        if (UnattendedTestRunner.IsActive)
            LastCompletedResultForTesting = result;
        BattleDamageTracker.RegisterPlan(searchedState, result);
        string? completedCheckpointId = CombatBugReportExporter.RecordCheckpoint(
            searchedState,
            currentTurnAdopted
                ? "search_current_turn_adopted"
                : routeAdopted
                    ? "search_route_adopted"
                    : "search_completed",
            result,
            DescribeReplanAudit(),
            precomputedStateText: search.WorldlineInput?.Root.ContinuationStamp.StateText);
        bool isRouteAdoptionWithExactVictory = result.ResultScope == SolverResultScope.RouteAdoption
            && result.ExactTerminalRouteKey is { Won: true, HasCentiPrecision: true };
        if (SearchProgressGuards.ShouldObserveForBetterWorldline(
                _combat.ShowcaseMode,
                search.CompletedCSharpSearch,
                search.PlayerInputObserved,
                result.ResultScope == SolverResultScope.SearchCompletion,
                result.IsPreliminary,
                isRouteAdoptionWithExactVictory))
        {
            if (search.WorldlineInput is { } comparison)
            {
                _combat.Worldline.ObserveSearch(searchedState, comparison, result, completedCheckpointId);
            }
            else
            {
                Entry.Logger.Info(
                    $"[CombatSolver/Worldline] skip stage=controller reason=missing_worldline_input " +
                    $"turn={result.StartTurnNumber} scope={result.ResultScope}");
            }
        }
        else if (!_combat.ShowcaseMode)
        {
            _ = SearchProgressGuards.TryObserveForBetterWorldline(
                _combat.ShowcaseMode,
                search.CompletedCSharpSearch,
                search.PlayerInputObserved,
                result.ResultScope == SolverResultScope.SearchCompletion,
                result.IsPreliminary,
                isRouteAdoptionWithExactVictory,
                out string? observeSkipReason);
            Entry.Logger.Info(
                $"[CombatSolver/Worldline] skip stage=controller reason={observeSkipReason ?? "unknown"} " +
                $"turn={result.StartTurnNumber} scope={result.ResultScope} " +
                $"csharp={search.CompletedCSharpSearch} cached={result.WasRestoredFromCache} " +
                $"player_input={search.PlayerInputObserved} prelim={result.IsPreliminary}");
        }
        SolverOverlaySnapshot completedSnapshot = currentTurnAdopted
            ? SolverOverlaySnapshot.CaptureCurrentTurn(SolverCurrentTurnPreview.FromResult(result))
            : SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                result,
                UnexpectedReplanCount > 0,
                _combat.ReviewedWorldlinesTotal);
        SolverOverlay.ShowResult(
            host,
            routeAdopted ? MarkRouteAdopted(completedSnapshot) : completedSnapshot);
        SearchCompletionNotifier.Notify(SearchCompletionNotificationKind.Succeeded);
        if (currentTurnAdopted)
        {
            Entry.Logger.Info(
                $"[CombatSolver/Test] SEARCH_CURRENT_TURN_ADOPTED generation={generation} " +
                $"turn={result.StartTurnNumber} actions={result.BestNode.Actions.Count}");
        }
        else if (routeAdopted)
        {
            Entry.Logger.Info(
                $"[CombatSolver/Test] SEARCH_ROUTE_ADOPTED generation={generation} " +
                $"actions={result.BestNode.Actions.Count} continuations={result.Continuations.Count}");
        }
        Entry.Logger.Info(SolverDiagnostics.DescribeResult(result));
        if (currentTurnAdopted || search.DeployWhenReady)
            StartDeployment(host, searchedState, result);
        else if (_combat.FullAutoEnabled)
            StartFullAutoDeployment(host, searchedState, result);
    }

    private static void ApplyProjectionBaselines(SolverResult result)
    {
        CompleteProjectionBaseline? recalculationBaseline = _combat.PendingCompleteProjectionBaseline;
        _combat.PendingCompleteProjectionBaseline = null;
        if (recalculationBaseline != null
            && result.ProjectedBattleHpLost > recalculationBaseline.ProjectedBattleHpLost)
        {
            result.RecalculatedAfterCompleteProjection = true;
            result.PreviousProjectedBattleHpLost = recalculationBaseline.ProjectedBattleHpLost;
            result.RecalculationStateDifference = recalculationBaseline.StateDifference;
            Entry.Logger.Warn(
                $"[CombatSolver/Test] COMPLETE_ROUTE_RECALCULATION_WORSENED " +
                $"original_turn={recalculationBaseline.StartTurnNumber} current_turn={result.StartTurnNumber} " +
                $"previous_projected_battle_hp_lost={recalculationBaseline.ProjectedBattleHpLost} " +
                $"current_projected_battle_hp_lost={result.ProjectedBattleHpLost} " +
                $"increase={result.ProjectedBattleHpLossIncrease} {recalculationBaseline.StateDifference}");
            _combat.BugReportIssues.Record(
                CombatBugReportIssueKind.RecalculationHpLossIncreased,
                $"预计战损 {recalculationBaseline.ProjectedBattleHpLost} → {result.ProjectedBattleHpLost}，" +
                $"增加 {result.ProjectedBattleHpLossIncrease} HP");
        }
    }

    private static void ApplySearchFrameMetrics(SolverResult result, SolverSearchSession search)
    {
        result.MainThreadFrameCount = search.FrameCount;
        result.MainThreadFramesOver33Milliseconds = search.FramesOver33Milliseconds;
        result.MaxMainThreadFrameGapMilliseconds = search.MaxFrameGapMilliseconds;
        result.P95MainThreadFrameGapMilliseconds = search.FramePercentile(0.95d);
        result.P99MainThreadFrameGapMilliseconds = search.FramePercentile(0.99d);
        result.MainThreadFramesOver50Milliseconds = search.FramesOver50Milliseconds;
        result.MainThreadFramesOver100Milliseconds = search.FramesOver100Milliseconds;
    }

    private static SolverOverlaySnapshot MarkRouteAdopted(SolverOverlaySnapshot snapshot)
        => snapshot with
        {
            StatusText = SolverText.Get("方案就绪 · 已采用当前路线"),
            StatusTone = SolverOverlayTone.Success,
        };

    private static void ResetFullAutoDriftReplanState()
    {
        _fullAutoDriftTurn = null;
        _fullAutoDriftStamp = null;
        _fullAutoConsecutiveDriftReplans = 0;
        _lastFullAutoDeploymentResult = null;
        _lastFullAutoDeploymentStamp = null;
    }

    private static bool TryPauseFullAutoOnConsecutiveDriftReplan(
        NGame host,
        CombatState state,
        SearchReason reason,
        int turn,
        LiveCombatStamp stamp,
        ref bool deployWhenReady)
    {
        if (reason is not (SearchReason.DeploymentDrift or SearchReason.PlanExhausted)
            || !_combat.FullAutoEnabled)
        {
            ResetFullAutoDriftReplanState();
            return false;
        }

        if (_fullAutoDriftTurn == turn && _fullAutoDriftStamp == stamp)
        {
            _fullAutoConsecutiveDriftReplans++;
        }
        else
        {
            _fullAutoDriftTurn = turn;
            _fullAutoDriftStamp = stamp;
            _fullAutoConsecutiveDriftReplans = 1;
        }

        if (_fullAutoConsecutiveDriftReplans < FullAutoConsecutiveDriftReplanLimit)
            return false;

        int consecutiveCount = _fullAutoConsecutiveDriftReplans;
        SolverResult? restoredResult = _lastFullAutoDeploymentStamp == stamp
            ? _lastFullAutoDeploymentResult
            : null;
        ResetFullAutoDriftReplanState();
        _combat.FullAutoEnabled = false;
        _liveLastStopReason = "consecutive_drift_replans";
        LastFullAutoPausedForConsecutiveDriftForTesting = true;
        Entry.Logger.Warn(
            $"[CombatSolver/Test] FULL_AUTO_PAUSED reason=consecutive_drift_replans " +
            $"count={consecutiveCount} turn={turn} trigger={reason}");

        if (restoredResult != null)
        {
            ReplanCause triggerCause = reason == SearchReason.PlanExhausted
                ? ReplanCause.PlanExhausted
                : ReplanCause.DeploymentDrift;
            _combat.ReplanCounts[triggerCause] = _combat.ReplanCounts.GetValueOrDefault(triggerCause) + 1;
            _combat.State = state;
            _combat.LatestResult = restoredResult;
            _combat.LatestStamp = stamp;
            _combat.ContinuationSource = null;
            SolverOverlaySnapshot snapshot = SolverOverlaySnapshot.CaptureWithReviewedWorldlines(
                restoredResult,
                UnexpectedReplanCount > 0,
                _combat.ReviewedWorldlinesTotal);
            SolverOverlay.ShowResult(host, MarkFullAutoPausedForConsecutiveDrift(snapshot));
            return true;
        }

        deployWhenReady = false;
        SolverOverlay.RefreshControls();
        return false;
    }

    private static SolverOverlaySnapshot MarkFullAutoPausedForConsecutiveDrift(
        SolverOverlaySnapshot snapshot)
        => snapshot with
        {
            StatusText = SolverText.Get("已暂停执行"),
            StatusTone = SolverOverlayTone.Danger,
            SummaryText =
                $"[color={SolverUiTokens.Palette.DangerHex}]{SolverText.Get("求解器执行后的预测状态与实机不一致。")}[/color]" +
                FormatBugReportGuidanceSuffix(),
        };

    internal static int SearchesStartedForShowcase => _combat.SearchesStarted;

    internal static void AcceptShowcaseRoute(NGame host, CombatState state, SolverResult result)
    {
        AssertMainThread();
        CancelSearch();
        CancelDeployment();
        ResetFullAutoDriftReplanState();
        _combat.State = state;
        _combat.ShowcaseMode = true;
        _combat.LatestResult = result;
        _combat.LatestStamp = LiveCombatStamp.Capture(state);
        _combat.ContinuationSource = result;
        _combat.Divergence.RecordValidatedRoute(_combat.Divergence.CurrentInputSequence);
        _combat.AutomaticSearchPaused = false;
        _combat.FullAutoEnabled = false;
        BattleDamageTracker.RegisterPlan(state, result);
        SolverOverlaySnapshot snapshot = SolverOverlaySnapshot.CaptureWithReviewedWorldlines(result, false, 0) with
        {
            StatusText = "预计算录像路线 · 未启动本地搜索",
            StatusTone = SolverOverlayTone.Success,
        };
        SolverOverlay.ShowResult(host, snapshot);
        Entry.Logger.Info($"[CombatSolver/Showcase] ROUTE_ACCEPTED turn={result.StartTurnNumber} end_turn={result.CombatEndedTurn} local_searches=0");
    }

    private static void StopShowcaseRoute(NGame host, string message)
    {
        _combat.FullAutoEnabled = false;
        ResetFullAutoDriftReplanState();
        _combat.AutomaticSearchPaused = true;
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        _combat.ContinuationSource = null;
        SolverOverlay.Show(host, $"[b]录像路线已停止[/b]\n{message}\n此临时对局不会自动重新计算。");
        Entry.Logger.Warn("[CombatSolver/Showcase] ROUTE_MISMATCH stopped=true replan=false");
    }

    private static void StartFullAutoDeployment(NGame host, CombatState state, SolverResult result)
    {
        if (_stopFullAutoOnWorseRecalculation
            && !result.WasReused
            && result.ProjectedBattleHpLossIncrease > 0)
        {
            _combat.BugReportIssues.Record(
                CombatBugReportIssueKind.FullAutoStoppedAfterWorseRecalculation,
                $"第 {result.StartTurnNumber} 回合，预计战损 {result.PreviousProjectedBattleHpLost} → {result.ProjectedBattleHpLost}");
            _combat.FullAutoEnabled = false;
            _liveLastStopReason = "worse_recalculation";
            ResetFullAutoDriftReplanState();
            LastFullAutoStoppedForWorseRecalculationForTesting = true;
            SolverOverlay.RefreshControls();
            SolverOverlay.ShowFullAutoStoppedAfterWorseRecalculation(
                result.StartTurnNumber,
                result.PreviousProjectedBattleHpLost,
                result.ProjectedBattleHpLost);
            Entry.Logger.Info(
                $"[CombatSolver/Test] FULL_AUTO_STOP reason=worse_recalculation " +
                $"turn={result.StartTurnNumber} increase={result.ProjectedBattleHpLossIncrease}");
            return;
        }
        if (_stopFullAutoOnCombatEnd && result.CombatEndedTurn == result.StartTurnNumber)
        {
            _combat.FullAutoEnabled = false;
            _liveLastStopReason = "combat_end_turn";
            ResetFullAutoDriftReplanState();
            SolverOverlay.RefreshControls();
            SolverOverlay.ShowFullAutoStoppedAtCombatEnd(result.StartTurnNumber);
            Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_STOP reason=combat_end_turn turn={result.StartTurnNumber}");
            return;
        }
        if (_stopFullAutoOnDeathTurn && result.DeathTurn == result.StartTurnNumber)
        {
            _combat.BugReportIssues.Record(
                CombatBugReportIssueKind.FullAutoStoppedAtDeathTurn,
                $"第 {result.StartTurnNumber} 回合");
            _combat.FullAutoEnabled = false;
            _liveLastStopReason = "death_turn";
            ResetFullAutoDriftReplanState();
            SolverOverlay.RefreshControls();
            SolverOverlay.ShowFullAutoStoppedAtDeathTurn(result.StartTurnNumber);
            Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_STOP reason=death_turn turn={result.StartTurnNumber}");
            return;
        }

        _liveLastStopReason = null;
        Entry.Logger.Info($"[CombatSolver/Test] FULL_AUTO_DEPLOY turn={result.StartTurnNumber}");
        StartDeployment(host, state, result);
    }

    private static void StartDeployment(NGame host, CombatState state, SolverResult result)
    {
        _combat.UploadPolicy.Observe(state);
        if (_combat.FullAutoEnabled && ReferenceEquals(_combat.LatestResult, result))
        {
            _lastFullAutoDeploymentResult = result;
            _lastFullAutoDeploymentStamp = _combat.LatestStamp;
        }
        bool hasCurrentTurnPlan = result.BestNode.Actions.Any(action =>
            action.Turn == result.StartTurnNumber
            && (action.IsExecutable || action.Kind == PlanActionKind.EndTurn));
        if (!hasCurrentTurnPlan)
        {
            _combat.ContinuationSource = null;
            Entry.Logger.Warn(
                $"[CombatSolver/Test] DEPLOY_REPLAN turn={result.StartTurnNumber} reason=turn_plan_exhausted");
            RequestSearch(
                host,
                state,
                SearchReason.PlanExhausted,
                deployWhenReady: !_combat.FullAutoEnabled);
            return;
        }

        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        CancelDeployment();
        SolverDeploymentSession deployment = new() { State = state, StartTurnNumber = result.StartTurnNumber };
        _deployment = deployment;
        int actionCount = result.BestNode.Actions.Count(action =>
            action.Turn == result.StartTurnNumber && action.IsExecutable);
        SolverSettingsSnapshot deploymentSettings = SolverSettings.Capture();
        SolverOverlay.ShowDeploying(host, result.StartTurnNumber, actionCount);
        Task deploymentTask = DeployCurrentTurn(
            host,
            state,
            result,
            deploymentSettings,
            deployment,
            deployment.Cancellation.Token);
        deployment.Operation = deploymentTask;
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            deploymentTask = UnattendedAsyncActivityTracker.Track(deploymentTask);
        TaskHelper.RunSafely(deploymentTask);
    }

    internal static List<PlanCardChoice> CaptureDeploymentActionChoices(PlanAction action)
        => [.. action.GetActionChoicesInExecutionOrder()];

    internal static async Task DeployResolvedTurnForTesting(NGame host, CombatState state, SolverResult result)
    {
        AssertMainThread();
        if (!UnattendedTestRunner.IsActive || _deployment != null)
            throw new InvalidOperationException("Resolved-turn deployment requires an idle unattended request.");
        SolverOverlay.ShowResult(host, SolverOverlaySnapshot.CaptureWithReviewedWorldlines(result, false, 0));
        int count = result.BestNode.Actions.Count(action => action.Turn == result.StartTurnNumber && action.IsExecutable);
        SolverOverlay.ShowDeploying(host, result.StartTurnNumber, count);
        SolverDeploymentSession deployment = new() { State = state, StartTurnNumber = result.StartTurnNumber };
        _deployment = deployment;
        deployment.Operation = DeployCurrentTurn(host, state, result, SolverSettings.Capture(), deployment, deployment.Cancellation.Token);
        await deployment.Operation;
    }

    internal static PlanCardChoice[] CaptureDeploymentEndTurnChoices(PlanAction action)
        => action.TurnStartChoices?.Where(choice =>
            choice.Timing is PlanChoiceTiming.PlayerTurnEnd or PlanChoiceTiming.EnemyTurn).ToArray() ?? [];

    internal static async Task AwaitDeploymentActionChoicesAsync(NativeChoiceSession session, Task actionCompletion,
        int endTurnChoiceCount, CancellationToken token)
    {
        if (endTurnChoiceCount == 0)
        {
            await session.AwaitProducerAndCompleteAsync(actionCompletion);
            return;
        }
        await session.AwaitPhaseAsync(actionCompletion);
        await session.WaitForAllPlansConsumedAsync(token);
        await session.CompleteAndDetachAsync();
    }

    private static async Task DeployCurrentTurn(
        NGame host,
        CombatState state,
        SolverResult result,
        SolverSettingsSnapshot deploymentSettings,
        SolverDeploymentSession deployment,
        CancellationToken token)
    {
        AssertMainThread();
        bool measureDeploymentTiming = UnattendedTestRunner.IsActive;
        long deploymentStartedAt = measureDeploymentTiming
            ? Stopwatch.GetTimestamp()
            : 0;
        int turn = result.StartTurnNumber;
        List<PlanAction> actions = result.BestNode.Actions
            .Where(action => action.Turn == turn && action.IsExecutable)
            .ToList();
        PlanAction? plannedEndTurn = result.BestNode.Actions
            .FirstOrDefault(action => action.Turn == turn && action.Kind == PlanActionKind.EndTurn);
        FastModeType originalFastMode = SaveManager.Instance.PrefsSave.FastMode;
        FastModeType? overrideFastMode = ResolveDeploymentFastMode(deploymentSettings.DeploymentFastMode);
        try
        {
            if (overrideFastMode is { } requestedFastMode)
                SaveManager.Instance.PrefsSave.FastMode = requestedFastMode;
            Entry.Logger.Info(
                $"[CombatSolver/Test] DEPLOY_START turn={turn} action_count={actions.Count} " +
                $"fast_mode={deploymentSettings.DeploymentFastMode} " +
                $"inter_action_delay_seconds={deploymentSettings.DeploymentInterActionDelaySeconds:0.###}");
            for (int actionIndex = 0; actionIndex < actions.Count; actionIndex++)
            {
                PlanAction action = actions[actionIndex];
                token.ThrowIfCancellationRequested();
                if (!IsSamePlayableTurn(state, turn))
                    throw new InvalidOperationException("部署途中已不再是原玩家回合。");

                Player player = LocalContext.GetMe(state)!;
                Creature? target = state.GetCreature(action.TargetCombatId);
                string actionTitle = action.Kind == PlanActionKind.UsePotion
                    ? SolverUiModelNames.Potion(action.PotionId, action.PotionTitle)
                    : SolverUiModelNames.Card(action.CardId, action.CardUpgradeLevel, action.CardTitle);
                SolverOverlay.ShowDeploymentStep(turn, actionIndex, actions.Count, actionTitle);
                List<PlanCardChoice> actionChoices = CaptureDeploymentActionChoices(action);
                PlanCardChoice[] phaseChoices = CaptureDeploymentEndTurnChoices(action);
                actionChoices.AddRange(phaseChoices);
                if (actionChoices.Count > 0)
                {
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] DEPLOY_CHOICE_PLAN turn={turn} card={action.CardId} " +
                        $"count={actionChoices.Count} sources={string.Join(',', actionChoices.Select(choice =>
                            string.IsNullOrEmpty(choice.SourceId) ? choice.Effect.ToString() : choice.SourceId))} " +
                        $"cards={string.Join(';', actionChoices.Select(choice =>
                            $"{choice.Effect}:{string.Join(',', choice.Cards.Select(card =>
                                $"{card.CardId}+{card.UpgradeLevel}#src{card.SourceOccurrence}/opt{card.OptionOccurrence}"))}"))}");
                }
                using NativeChoiceSession choiceSession = NativeChoiceRuntime.Begin(
                    state,
                    player,
                    $"deployment:{turn}:{actionIndex}:{action.CardId ?? action.PotionId}");
                choiceSession.SetPlanAndStartDriving(host, actionChoices, token,
                    detachOnLastSelection: phaseChoices.Length > 0);
                long actionStartedAt = measureDeploymentTiming
                    ? Stopwatch.GetTimestamp()
                    : 0;
                GameAction queuedAction;
                Task actionCompletion;
                if (action.Kind == PlanActionKind.UsePotion)
                {
                    PotionModel? potion = player.GetPotionAtSlotIndex(action.PotionSlot);
                    if (potion is null)
                    {
                        Entry.Logger.Warn(
                            $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=potion_missing " +
                            $"potion={action.PotionId} slot={action.PotionSlot}");
                        _combat.ContinuationSource = null;
                        CompleteDeployment(deployment);
                        RequestSearch(
                            host,
                            state,
                            SearchReason.DeploymentDrift,
                            deployWhenReady: !_combat.FullAutoEnabled);
                        return;
                    }
                    if (!string.Equals(potion.Id.Entry, action.PotionId, StringComparison.Ordinal))
                    {
                        Entry.Logger.Warn(
                            $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=potion_mismatch " +
                            $"slot={action.PotionSlot} actual={potion.Id.Entry} expected={action.PotionId}");
                        _combat.ContinuationSource = null;
                        CompleteDeployment(deployment);
                        RequestSearch(
                            host,
                            state,
                            SearchReason.DeploymentDrift,
                            deployWhenReady: !_combat.FullAutoEnabled);
                        return;
                    }
                    queuedAction = await EnqueueAndCaptureActionAsync(
                        candidate => candidate is UsePotionAction usePotion
                            && ReferenceEquals(usePotion.Player, player)
                            && usePotion.PotionIndex == (uint)action.PotionSlot,
                        () => potion.EnqueueManualUse(target),
                        token);
                    actionCompletion = queuedAction.CompletionTask;
                    LastDeployedActionStartedAtMillisecondsForTesting = System.Environment.TickCount64;
                    Interlocked.Exchange(ref _liveLastActionUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    DeployedPotionIdsForTesting.Add(action.PotionId);
                    Entry.Logger.Info($"[CombatSolver/Test] DEPLOY_ACTION turn={turn} potion={action.PotionId} slot={action.PotionSlot} target_index={action.TargetIndex} target_combat_id={action.TargetCombatId?.ToString() ?? "-"}");
                }
                else
                {
                    List<CardModel> hand = player.PlayerCombatState!.Hand.Cards.ToList();
                    CardModel card = FindCardForDeployment(hand, action);
                    if (!card.CanPlayTargeting(target))
                    {
                        bool targetValid = card.IsValidTarget(target);
                        bool cardPlayable = card.CanPlay(out UnplayableReason reason, out AbstractModel? preventer);
                        Entry.Logger.Warn(
                            $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=card_unplayable " +
                            $"card={action.CardId} occurrence={action.CardOccurrence} target_valid={targetValid} " +
                            $"can_play={cardPlayable} unplayable_reason={reason} " +
                            $"preventer={preventer?.Id.Entry ?? "-"} energy={player.PlayerCombatState.Energy} " +
                            $"stars={player.PlayerCombatState.Stars} energy_cost={card.EnergyCost.GetAmountToSpend()} " +
                            $"star_cost={card.GetStarCostWithModifiers()}");
                        _combat.ContinuationSource = null;
                        CompleteDeployment(deployment);
                        RequestSearch(
                            host,
                            state,
                            SearchReason.DeploymentDrift,
                            deployWhenReady: !_combat.FullAutoEnabled);
                        return;
                    }
                    queuedAction = await EnqueueAndCaptureActionAsync(
                        candidate => candidate is PlayCardAction playCard
                            && ReferenceEquals(playCard.NetCombatCard.ToCardModelOrNull(), card),
                        () =>
                        {
                            if (!card.TryManualPlay(target))
                                throw new InvalidOperationException($"部署卡牌 {action.CardId} 在入队时失去可用状态。");
                        },
                        token);
                    actionCompletion = queuedAction.CompletionTask;
                    LastDeployedActionStartedAtMillisecondsForTesting = System.Environment.TickCount64;
                    Interlocked.Exchange(ref _liveLastActionUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    DeployedCardIdsForTesting.Add(card.Id.Entry);
                    Entry.Logger.Info($"[CombatSolver/Test] DEPLOY_ACTION turn={turn} card={action.CardId} target_index={action.TargetIndex} target_combat_id={action.TargetCombatId?.ToString() ?? "-"} choice={action.Choice?.Effect.ToString() ?? "-"}");
                }
                try
                {
                    await AwaitDeploymentActionChoicesAsync(choiceSession, actionCompletion, phaseChoices.Length, token);
                    // Native CompletionTask also completes successfully when ExecuteAction faults.
                    if (queuedAction.Exception is { } actionFailure)
                        throw new InvalidOperationException(
                            $"Native deployment action failed: turn={turn} action_index={actionIndex} " +
                            $"action={action.CardId ?? action.PotionId} target={action.TargetCombatId}.",
                            actionFailure);
                    ResetFullAutoDriftReplanState();
                    RunStatistics.Activity(state, execution: true, auto: _combat.FullAutoEnabled);
                }
                catch (NativeChoicePlanMismatchException)
                {
                    choiceSession.ReleaseVisibleSurface();
                    throw;
                }
                catch (NativeChoiceSurfaceMismatchException)
                {
                    choiceSession.ReleaseVisibleSurface();
                    throw;
                }
                if (measureDeploymentTiming)
                {
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] DEPLOY_ACTION_COMPLETE turn={turn} action_index={actionIndex} " +
                        $"action={action.CardId ?? action.PotionId ?? action.Kind.ToString()} " +
                        $"elapsed_ms={Stopwatch.GetElapsedTime(actionStartedAt).TotalMilliseconds:F1}");
                }
                {
                    PlayerCombatState liveState = player.PlayerCombatState!;
                    Entry.Logger.Info(
                        $"[CombatSolver/Debug] DEPLOY_STATE turn={turn} action_index={actionIndex} " +
                        $"action={action.CardId ?? action.PotionId ?? action.Kind.ToString()} " +
                        $"target={action.TargetCombatId} hp={player.Creature.CurrentHp} block={player.Creature.Block} " +
                        $"energy={liveState.Energy} hand={string.Join(',', liveState.Hand.Cards.Select(card => card.Id.Entry))} " +
                        $"draw={string.Join(',', liveState.DrawPile.Cards.Select(card => card.Id.Entry))} " +
                        $"discard={string.Join(',', liveState.DiscardPile.Cards.Select(card => card.Id.Entry))} " +
                        $"exhaust={string.Join(',', liveState.ExhaustPile.Cards.Select(card => card.Id.Entry))} " +
                        $"enemies={string.Join(',', state.Enemies.Select(enemy =>
                            $"{enemy.Monster?.Id.Entry ?? "null"}:{enemy.CurrentHp}/{enemy.Block}"))} " +
                        $"powers={string.Join(',', player.Creature.Powers.Select(power =>
                            $"{power.Id.Entry}:{power.Amount}/{power.AmountOnTurnStart}"))}");
                }
                SolverOverlay.ShowDeploymentStep(turn, actionIndex + 1, actions.Count, null);
                await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
                if (actionIndex + 1 < actions.Count
                    && deploymentSettings.DeploymentInterActionDelaySeconds > 0d)
                {
                    await WaitForDeploymentDelayAsync(
                        host,
                        deploymentSettings.DeploymentInterActionDelaySeconds,
                        token);
                }
            }

            if (CombatManager.Instance.IsInProgress && IsSamePlayableTurn(state, turn))
            {
                if (plannedEndTurn == null)
                {
                    Entry.Logger.Warn(
                        $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=turn_plan_exhausted " +
                        $"executed_actions={actions.Count}");
                    _combat.ContinuationSource = null;
                    CompleteDeployment(deployment);
                    RequestSearch(
                        host,
                        state,
                        SearchReason.PlanExhausted,
                        deployWhenReady: !_combat.FullAutoEnabled);
                    return;
                }
                Player player = LocalContext.GetMe(state)!;
                if (_combat.FullAutoEnabled
                    && (_stopFullAutoOnDeathTurn || _stopFullAutoOnWorseRecalculation))
                {
                    await UnattendedTestRunner.ApplyScheduledPreEndTurnDriftAsync(state, turn);
                    LiveEndTurnRiskProjection liveRisk = LiveEndTurnRiskEvaluator.Evaluate(
                        state,
                        plannedEndTurn.TurnStartChoices);
                    int plannedHpLoss = result.RequireHpLostForTurn(turn);
                    bool worsened = liveRisk.HpLost > plannedHpLoss;
                    if ((_stopFullAutoOnDeathTurn && liveRisk.PlayerDead)
                        || (_stopFullAutoOnWorseRecalculation && worsened))
                    {
                        _combat.UploadPolicy.Observe(state);
                        _combat.BugReportIssues.Record(
                            liveRisk.PlayerDead
                                ? CombatBugReportIssueKind.FullAutoStoppedAtLiveRiskDeath
                                : CombatBugReportIssueKind.FullAutoStoppedAtLiveRiskWorsening,
                            $"第 {turn} 回合，路线预计 {plannedHpLoss} HP，实机复核 {liveRisk.HpLost} HP");
                        _combat.FullAutoEnabled = false;
                        _liveLastStopReason = "live_end_turn_risk";
                        ResetFullAutoDriftReplanState();
                        LastFullAutoStoppedAtLiveRiskForTesting = true;
                        _combat.ContinuationSource = null;
                        SolverOverlay.RefreshControls();
                        SolverOverlay.ShowFullAutoStoppedAtLiveRisk(
                            turn,
                            plannedHpLoss,
                            liveRisk.HpLost,
                            liveRisk.PlayerDead);
                        Entry.Logger.Warn(
                            $"[CombatSolver/Test] FULL_AUTO_STOP reason=live_end_turn_risk turn={turn} " +
                            $"planned_hp_lost={plannedHpLoss} live_hp_lost={liveRisk.HpLost} " +
                            $"hp_before={liveRisk.HpBefore} hp_after={liveRisk.HpAfter} " +
                            $"player_dead={liveRisk.PlayerDead} moves={liveRisk.MonsterMoves}");
                        return;
                    }
                }
                _combat.LastSolverDeployedTurn = turn;
                SolverOverlay.ShowEndTurnDeploymentStep();
                await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
                token.ThrowIfCancellationRequested();
                PlanCardChoice[] endTurnChoices = CaptureDeploymentEndTurnChoices(plannedEndTurn);
                if (endTurnChoices.Length > 0)
                {
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] DEPLOY_END_TURN_CHOICE_PLAN turn={turn} " +
                        $"count={endTurnChoices.Length} sources={string.Join(',', endTurnChoices.Select(choice => choice.SourceId))}");
                    using NativeChoiceSession choiceSession = NativeChoiceRuntime.Begin(
                        state,
                        player,
                        $"deployment_end_turn:{turn}");
                    choiceSession.SetPlanAndStartDriving(host, endTurnChoices, token, detachOnLastSelection: true);
                    CombatManager.Instance.OnEndedTurnLocally();
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turn));
                    try
                    {
                        await choiceSession.WaitForAllPlansConsumedAsync(token);
                    }
                    catch (NativeChoicePlanMismatchException)
                    {
                        choiceSession.ReleaseVisibleSurface();
                        throw;
                    }
                    catch (NativeChoiceSurfaceMismatchException)
                    {
                        choiceSession.ReleaseVisibleSurface();
                        throw;
                    }
                    await choiceSession.CompleteAndDetachAsync();
                }
                else
                {
                    CombatManager.Instance.OnEndedTurnLocally();
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turn));
                }
                SolverOverlay.ShowDeploymentComplete(host, turn, actions.Count, endedTurn: true);
                Interlocked.Exchange(ref _liveLastActionUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string deploymentEndMessage =
                    $"[CombatSolver/Test] DEPLOY_END turn={turn} action_count={actions.Count} end_turn=true " +
                    $"forecast_turn_start_choices={plannedEndTurn.TurnStartChoices?.Count ?? 0} " +
                    $"end_turn_choices={endTurnChoices.Length}";
                if (measureDeploymentTiming)
                {
                    deploymentEndMessage +=
                        $" elapsed_ms={Stopwatch.GetElapsedTime(deploymentStartedAt).TotalMilliseconds:F1}";
                }
                Entry.Logger.Info(deploymentEndMessage);
                _combat.LastSolverDeployedTurn = turn;
                _combatSolverDeploysCompleted++;
                _combat.Divergence.RecordSolverTurnCompleted(turn);
                ResetFullAutoDriftReplanState();
            }
            else
            {
                SolverOverlay.ShowDeploymentComplete(host, turn, actions.Count, endedTurn: false);
                string deploymentEndMessage =
                    $"[CombatSolver/Test] DEPLOY_END turn={turn} action_count={actions.Count} " +
                    $"end_turn=false combat_or_turn_finished=true";
                if (measureDeploymentTiming)
                {
                    deploymentEndMessage +=
                        $" elapsed_ms={Stopwatch.GetElapsedTime(deploymentStartedAt).TotalMilliseconds:F1}";
                }
                Entry.Logger.Info(deploymentEndMessage);
                _combat.LastSolverDeployedTurn = turn;
                _combatSolverDeploysCompleted++;
                _combat.Divergence.RecordSolverTurnCompleted(turn);
                ResetFullAutoDriftReplanState();
            }
        }
        catch (OperationCanceledException)
        {
            ResetFullAutoDriftReplanState();
            Entry.Logger.Info($"[CombatSolver/Test] DEPLOY_CANCELED turn={turn}");
        }
        catch (InvalidOperationException ex) when (IsMissingDeploymentCard(ex))
        {
            _combat.ContinuationSource = null;
            CompleteDeployment(deployment);
            Entry.Logger.Warn(
                $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=card_missing " +
                $"message={ex.Message}");
            RequestSearch(
                host,
                state,
                SearchReason.DeploymentDrift,
                deployWhenReady: !_combat.FullAutoEnabled);
        }
        catch (InvalidOperationException ex) when (IsDeploymentTurnDrift(ex))
        {
            _combat.ContinuationSource = null;
            CompleteDeployment(deployment);
            Entry.Logger.Warn(
                $"[CombatSolver/Test] DEPLOY_REPLAN turn={turn} reason=turn_drift " +
                $"message={ex.Message}");
            RequestSearch(
                host,
                state,
                SearchReason.DeploymentDrift,
                deployWhenReady: !_combat.FullAutoEnabled);
        }
        catch (NativeChoicePlanMismatchException ex)
        {
            PauseAfterNativeChoiceFailure(host, deployment, turn, ex);
        }
        catch (NativeChoiceSurfaceMismatchException ex)
        {
            PauseAfterNativeChoiceFailure(host, deployment, turn, ex);
        }
        catch (Exception ex)
        {
            _combat.UploadPolicy.Observe(state);
            _combat.ContinuationSource = null;
            _combat.FullAutoEnabled = false;
            _liveLastStopReason = "deploy_failure:" + ex.GetType().Name;
            ResetFullAutoDriftReplanState();
            _combat.AutomaticSearchPaused = true;
            _combat.AutomaticSearchPausedTurn = turn;
            _combat.BugReportIssues.RecordFailure(CombatBugReportIssueKind.DeploymentFailure, ex);
            SolverOverlay.Show(host, FormatDeploymentFailure(ex));
            Entry.Logger.Error($"[CombatSolver/Test] DEPLOY_FAILURE turn={turn} exception={ex}");
        }
        finally
        {
            try
            {
                if (overrideFastMode.HasValue)
                {
                    SaveManager.Instance.PrefsSave.FastMode = originalFastMode;
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] DEPLOY_SPEED_RESTORED turn={turn} restored={originalFastMode}");
                }
                if (measureDeploymentTiming)
                {
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] DEPLOY_FINISH turn={turn} " +
                        $"elapsed_ms={Stopwatch.GetElapsedTime(deploymentStartedAt).TotalMilliseconds:F1}");
                }
            }
            finally
            {
                CompleteDeployment(deployment);
                DisposeDeploymentCancellationOnce(deployment);
                SolverOverlay.RefreshControls();
            }
        }
    }

    private static void PauseAfterNativeChoiceFailure(NGame host, SolverDeploymentSession deployment, int turn, Exception failure)
    {
        _combat.UploadPolicy.Observe(deployment.State!);
        _combat.ContinuationSource = null;
        _combat.FullAutoEnabled = false;
        _liveLastStopReason = "native_choice_paused";
        ResetFullAutoDriftReplanState();
        _combat.AutomaticSearchPaused = true;
        _combat.AutomaticSearchPausedTurn = turn;
        _combat.BugReportIssues.RecordFailure(CombatBugReportIssueKind.DeploymentFailure, failure);
        CompleteDeployment(deployment);
        SolverOverlay.Show(host, SolverText.Get("自动选牌未完成，已暂停执行。当前选择交还手动操作，完成后点击“重新计算”。"));
        Entry.Logger.Error($"[CombatSolver/Test] DEPLOY_CHOICE_PAUSED turn={turn} exception={failure}");
    }

    internal static CardModel FindCardForDeployment(
        IReadOnlyList<CardModel> hand,
        PlanAction action)
    {
        if (!string.IsNullOrEmpty(action.CardStateKey))
        {
            CardModel? stateMatch = hand
                .Where(card => string.Equals(
                    HotImportSupport.FormatLiveChoiceCardKey(card),
                    action.CardStateKey,
                    StringComparison.Ordinal))
                .Skip(action.CardStateOccurrence)
                .FirstOrDefault();
            return stateMatch ?? throw new InvalidOperationException(
                $"部署时找不到计划中的手牌状态 {action.CardId}@{action.CardStateOccurrence}；" +
                $"当前手牌={string.Join(',', hand.Select(card => HotImportSupport.FormatLiveChoiceCardKey(card)))}。");
        }

        return hand
            .Where(card => string.Equals(card.Id.Entry, action.CardId, StringComparison.Ordinal))
            .Skip(action.CardOccurrence)
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"部署时找不到手牌 {action.CardId}#{action.CardOccurrence}；" +
                $"当前手牌={string.Join(',', hand.Select(card => card.Id.Entry))}。");
    }

    private static bool IsMissingDeploymentCard(InvalidOperationException exception)
        => exception.Message.StartsWith("部署时找不到计划中的手牌状态 ", StringComparison.Ordinal)
            || exception.Message.StartsWith("部署时找不到手牌 ", StringComparison.Ordinal);

    private static bool IsDeploymentTurnDrift(InvalidOperationException exception)
        => string.Equals(
            exception.Message,
            "部署途中已不再是原玩家回合。",
            StringComparison.Ordinal);

    internal static async Task<GameAction> EnqueueAndCaptureActionAsync(
        Func<GameAction, bool> matches,
        Action enqueue,
        CancellationToken token)
    {
        TaskCompletionSource<GameAction> captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ActionExecutor executor = RunManager.Instance.ActionExecutor;
        void OnBeforeActionExecuted(GameAction action)
        {
            if (matches(action))
                captured.TrySetResult(action);
        }

        executor.BeforeActionExecuted += OnBeforeActionExecuted;
        try
        {
            enqueue();
            return await captured.Task.WaitAsync(token);
        }
        finally
        {
            executor.BeforeActionExecuted -= OnBeforeActionExecuted;
        }
    }

    internal static async Task WaitForTurnStartDeploymentDelayAsync(
        NGame host,
        int turn,
        CancellationToken token = default)
    {
        double seconds = SolverSettings.Capture().DeploymentInterActionDelaySeconds;
        if (seconds <= 0d)
            return;
        long startedAt = System.Environment.TickCount64;
        Entry.Logger.Info(
            $"[CombatSolver/Test] TURN_START_DEPLOY_DELAY turn={turn} seconds={seconds:0.###}");
        await WaitForDeploymentDelayAsync(host, seconds, token);
        Entry.Logger.Info(
            $"[CombatSolver/Test] TURN_START_DEPLOY_DELAY_COMPLETE turn={turn} " +
            $"elapsed_ms={System.Environment.TickCount64 - startedAt}");
    }

    private static async Task WaitForDeploymentDelayAsync(
        NGame host,
        double seconds,
        CancellationToken token)
    {
        SceneTreeTimer delay = host.GetTree().CreateTimer(
            seconds,
            processAlways: false,
            processInPhysics: false,
            ignoreTimeScale: false);
        await AwaitSceneTreeTimerAsync(host, delay).WaitAsync(token);
    }

    private static async Task AwaitSceneTreeTimerAsync(NGame host, SceneTreeTimer delay)
        => await host.ToSignal(delay, SceneTreeTimer.SignalName.Timeout);

    private static void DeferSearchUntilRootCaptureBarrier(
        NGame host,
        CombatState state,
        SearchReason reason,
        bool deployWhenReady,
        Task barrier)
    {
        CancelDeferredSearch();
        CancellationTokenSource cancellation = new();
        _deferredSearchCts = cancellation;
        int requestId = ++_deferredSearchId;
        int lifecycleGeneration = Volatile.Read(ref _combatLifecycleGeneration);
        Entry.Logger.Info(
            $"[CombatSolver/Test] SEARCH_ROOT_CAPTURE_DEFERRED reason={reason} " +
            $"lifecycle_epoch={lifecycleGeneration}");
        PendingDeferredSearchReleases.RemoveAll(static task => task.IsCompleted);
        Task operation = ResumeDeferredSearchAsync(
            host,
            state,
            reason,
            deployWhenReady,
            barrier,
            cancellation,
            requestId,
            lifecycleGeneration);
        PendingDeferredSearchReleases.Add(operation);
        TaskHelper.RunSafely(operation);
    }

    private static async Task ResumeDeferredSearchAsync(
        NGame host,
        CombatState state,
        SearchReason reason,
        bool deployWhenReady,
        Task barrier,
        CancellationTokenSource cancellation,
        int requestId,
        int lifecycleGeneration)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            await barrier.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            TaskCompletionSource callbackCompleted = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SolverDispatcher.Post(() =>
            {
                try
                {
                    bool ownsDeferredRequest = requestId == _deferredSearchId
                        && ReferenceEquals(_deferredSearchCts, cancellation);
                    if (token.IsCancellationRequested
                        || !ownsDeferredRequest
                        || Volatile.Read(ref _combatLifecycleGeneration) != lifecycleGeneration
                        || !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state))
                    {
                        if (ownsDeferredRequest)
                            _deferredSearchCts = null;
                        return;
                    }
                    _deferredSearchCts = null;
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] SEARCH_ROOT_CAPTURE_RESUMED reason={reason} " +
                        $"lifecycle_epoch={lifecycleGeneration}");
                    RequestSearch(host, state, reason, deployWhenReady);
                }
                finally
                {
                    callbackCompleted.TrySetResult();
                }
            });
            // Even a canceled request waits for its queued callback. That callback owns the
            // final references to the old combat graph, so the combat-end barrier must not
            // declare quiescence merely because its token was canceled.
            await callbackCompleted.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Reset/newer request owns the deferred-search cancellation.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private static void CancelDeferredSearch()
    {
        CancellationTokenSource? cancellation = _deferredSearchCts;
        _deferredSearchCts = null;
        if (cancellation == null)
            return;
        _deferredSearchId++;
        cancellation.Cancel();
    }

    private static Task DrainDeferredSearchReleases()
    {
        if (PendingDeferredSearchReleases.Count == 0)
            return Task.CompletedTask;
        Task[] releases = PendingDeferredSearchReleases.ToArray();
        PendingDeferredSearchReleases.Clear();
        return Task.WhenAll(releases);
    }

    private static Task CancelAndDrainCombatDeferredOperations()
    {
        CancellationTokenSource cancellation = _combatDeferredOperationCancellation;
        _combatDeferredOperationCancellation = new CancellationTokenSource();
        cancellation.Cancel();
        if (PendingCombatDeferredOperations.Count == 0)
        {
            cancellation.Dispose();
            return Task.CompletedTask;
        }
        Task[] operations = PendingCombatDeferredOperations.ToArray();
        PendingCombatDeferredOperations.Clear();
        return ReleaseCombatDeferredOperationsAsync(operations, cancellation);
    }

    private static async Task ReleaseCombatDeferredOperationsAsync(
        Task[] operations,
        CancellationTokenSource cancellation)
    {
        try
        {
            await Task.WhenAll(operations)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private static void CancelSearch()
    {
        SolverSearchSession? search = _search;
        if (search == null)
        {
            InCombatSolverBackendState.ClearActive(null);
            return;
        }
        Volatile.Write(ref _search, null);
        InCombatSolverBackendState.ClearActive(search.Generation);
        PublishLiveSearchTerminal(search.LiveProgress, "Canceled", "计算已取消");
        search.PreliminaryResult = null;
        search.Interaction.RenderedRouteAdoptionSeed = null;
        Volatile.Write(ref search.Interaction.Progress, null);
        search.Cancellation.Cancel();
        if (!search.CallbackScheduled)
            search.CallbackCompletion.TrySetResult();
        QueueSearchReferenceRelease(search);
    }

    private static string FormatSearchFailure(
        Exception exception,
        bool parallelSearchWasEnabled)
        => exception.GetBaseException() is IncompatibleGameplayModException incompatible
           ? FormatIncompatibleModFailure(incompatible)
           : $"[color={SolverUiTokens.Palette.DangerHex}][b]{SolverText.Get("计算失败")}[/b]\n" +
           $"{EscapeRichText(exception.Message)}[/color]" +
           FormatBugReportGuidanceSuffix(parallelSearchWasEnabled);

    internal static string FormatDeploymentFailure(Exception exception)
        => exception.GetBaseException() is IncompatibleGameplayModException incompatible
           ? FormatIncompatibleModFailure(incompatible)
           : $"[color={SolverUiTokens.Palette.DangerHex}][b]{SolverText.Get("自动执行中止")}[/b]\n" +
           $"{EscapeRichText(exception.Message)}[/color]" +
           FormatBugReportGuidanceSuffix();

    internal static string FormatTurnSetupFailure(
        Exception exception,
        bool parallelSearchWasEnabled)
        => exception.GetBaseException() is IncompatibleGameplayModException incompatible
           ? FormatIncompatibleModFailure(incompatible)
           : $"[color={SolverUiTokens.Palette.DangerHex}][b]{SolverText.Get("回合准备选牌失败")}[/b]\n" +
           $"{EscapeRichText(exception.GetBaseException().Message)}[/color]" +
           FormatBugReportGuidanceSuffix(parallelSearchWasEnabled);

    private static string FormatBugReportGuidanceSuffix(bool parallelSearchWasEnabled = false)
    {
        if (AllowsPlayerUploadGuidance)
        {
            return "\n" + (parallelSearchWasEnabled
                ? SolverUiTokens.SearchFailureInstructionRichText(true)
                : SolverUiTokens.BugReportUploadInstructionRichText);
        }
        string envNotice = _combat.UploadPolicy.FormatNonVanillaUploadNoticeRichText();
        return string.IsNullOrEmpty(envNotice) ? string.Empty : "\n" + envNotice;
    }

    private static void ObserveBackendTelemetryForBugReport()
    {
        if (InCombatSolverBackendState.LastFallbackCodeForTesting != null)
            _combatSawRustFallback = true;
        InCombatBackendKind last = InCombatSolverBackendState.LastUsedBackendForTesting;
        if (last == InCombatBackendKind.RustKernel)
            _combatSawRustSuccess = true;
        else if (last == InCombatBackendKind.HotKernel)
            _combatSawCSharpSearch = true;
    }

    private static CombatExecutionStatsForBugReport CaptureCombatExecutionStats()
        => new(
            _combat.SearchesStarted,
            _combat.ContinuationsReused,
            _combat.RoutesRestored,
            _combatSolverDeploysCompleted,
            _combatSolverActionCount,
            _combatPlayerActionCount,
            _combatSystemActionCount,
            _combat.LastSolverDeployedTurn,
            ControlModeForBugReport,
            EngineBackendForBugReport,
            _combat.UploadPolicy.VanillaContentGatePassed);

    private static void CancelDeployment()
    {
        SolverDeploymentSession? deployment = _deployment;
        _deployment = null;
        if (deployment == null)
            return;
        deployment.Cancellation.Cancel();
        QueueDeploymentReferenceRelease(deployment);
    }

    private static async Task ReleaseDeploymentSessionAsync(SolverDeploymentSession deployment)
    {
        try
        {
            await deployment.Operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            deployment.Operation = Task.CompletedTask;
        }
        finally
        {
            DisposeDeploymentCancellationOnce(deployment);
            Interlocked.Increment(ref _deploymentReferenceReleaseCompletedCountForTesting);
        }
    }

    private static void QueueDeploymentReferenceRelease(SolverDeploymentSession deployment)
    {
        if (Interlocked.Exchange(ref deployment.ReferenceReleaseState, 1) != 0)
            return;
        PendingDeploymentReferenceReleases.RemoveAll(static task => task.IsCompleted);
        Interlocked.Increment(ref _deploymentReferenceReleaseScheduledCountForTesting);
        PendingDeploymentReferenceReleases.Add(ReleaseDeploymentSessionAsync(deployment));
    }

    private static Task DrainDeploymentReferenceReleases()
    {
        if (PendingDeploymentReferenceReleases.Count == 0)
            return Task.CompletedTask;
        Task[] releases = [.. PendingDeploymentReferenceReleases];
        PendingDeploymentReferenceReleases.Clear();
        return Task.WhenAll(releases);
    }

    private static void DisposeDeploymentCancellationOnce(SolverDeploymentSession deployment)
    {
        if (Interlocked.Exchange(ref deployment.CancellationDisposeState, 1) != 0)
            return;
        deployment.Cancellation.Dispose();
        Interlocked.Increment(ref _deploymentCtsDisposeCountForTesting);
    }

    private static CombatBugReportClassificationSnapshot CaptureBugReportClassification()
        => new(
            _combat.ReplanCounts.GetValueOrDefault(ReplanCause.StateMismatch),
            _combat.ReplanCounts.GetValueOrDefault(ReplanCause.DeploymentDrift),
            _combat.ReplanCounts.GetValueOrDefault(ReplanCause.ContinuationMissing),
            _combat.ReplanCounts.GetValueOrDefault(ReplanCause.PlanExhausted),
            _combat.ReplanCounts.GetValueOrDefault(ReplanCause.ManualDivergence),
            _combat.BugReportIssues.Snapshot());

    internal static CombatBugReportClassificationSnapshot CaptureBugReportClassificationForExport()
        => CombatManager.Instance.IsInProgress ? CaptureBugReportClassification()
            : _lastBugReportClassification ?? CaptureBugReportClassification();

    private static void CompleteDeployment(SolverDeploymentSession deployment)
    {
        if (ReferenceEquals(_deployment, deployment))
            _deployment = null;
    }

    private static FastModeType? ResolveDeploymentFastMode(SolverDeploymentFastMode mode)
        => mode switch
        {
            SolverDeploymentFastMode.FollowGame => null,
            SolverDeploymentFastMode.Normal => FastModeType.Normal,
            SolverDeploymentFastMode.Fast => FastModeType.Fast,
            SolverDeploymentFastMode.Instant => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };

    private static bool CanSolve(CombatState state, out string rejection)
    {
        Player? player = LocalContext.GetMe(state);
        if (_solverDisabled)
            rejection = "求解器已在设置中禁用。";
        else if (!CombatManager.Instance.IsInProgress)
            rejection = "当前没有进行中的战斗。";
        else if (state.Players.Count != 1)
            rejection = "第一版只支持单人战斗。";
        else if (state.CurrentSide != CombatSide.Player || player?.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
            rejection = "当前不是玩家出牌阶段。";
        else if (CombatManager.Instance.PlayerActionsDisabled)
            rejection = "玩家操作当前被游戏禁用。";
        else
        {
            rejection = string.Empty;
            return true;
        }
        return false;
    }

    private static bool IsSamePlayableTurn(CombatState state, int turn)
    {
        Player? player = LocalContext.GetMe(state);
        return ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)
            && state.CurrentSide == CombatSide.Player
            && player?.PlayerCombatState?.TurnNumber == turn
            && player.PlayerCombatState.Phase == PlayerTurnPhase.Play;
    }

    internal static CombatSolver.Api.LiveCombatTelemetrySnapshot CaptureLiveTelemetry()
    {
        CombatState? state = CombatManager.Instance.IsInProgress
            ? CombatManager.Instance.DebugOnlyGetState()
            : null;
        bool combatActive = state != null && CombatManager.Instance.IsInProgress;
        int turnNumber = combatActive
            ? LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber ?? 0
            : 0;
        bool isPlayerTurn = combatActive && state!.CurrentSide == CombatSide.Player;
        bool isSearching = IsSearching;
        bool isDeploying = IsDeploying;
        bool fullAuto = _combat.FullAutoEnabled;
        string statusCode = !combatActive ? "inactive"
            : !isPlayerTurn ? "enemy_turn"
            : isDeploying ? "deploying"
            : isSearching ? "searching"
            : _combat.AutomaticSearchPaused || !fullAuto ? "paused"
            : _combat.LatestResult != null ? "ready"
            : "idle";

        SolverResult? result = combatActive ? CurrentResultForBugReport : null;
        int? projectedHpLost = result?.ProjectedBattleHpLost;
        int? projectedFinalTurn = result == null
            ? null
            : result.CombatEndedTurn ?? result.BestNode.Actions.LastOrDefault()?.Turn;
        IReadOnlyList<string> plannedActions = result == null || turnNumber <= 0
            ? Array.Empty<string>()
            : result.BestNode.Actions
                .Where(action => action.Turn == turnNumber && action.IsExecutable)
                .Take(12)
                .Select(FormatLiveActionSummary)
                .ToArray();

        return new CombatSolver.Api.LiveCombatTelemetrySnapshot(
            CombatActive: combatActive,
            TurnNumber: turnNumber,
            IsPlayerTurn: isPlayerTurn,
            IsSearching: isSearching,
            IsDeploying: isDeploying,
            FullAutoEnabled: fullAuto,
            StatusCode: statusCode,
            LastStopReason: _liveLastStopReason,
            ProjectedBattleHpLost: projectedHpLost,
            ProjectedFinalTurn: projectedFinalTurn,
            PlannedActionSummaries: plannedActions,
            LastActionUtcMs: Interlocked.Read(ref _liveLastActionUtcMs));
    }

    internal static bool TryResumeFullAutoForLive(string reason)
    {
        if (!Entry.IsLiveAutoPilotMode || !Entry.Enabled || _solverDisabled || IsMultiplayerSession)
            return false;
        if (!NGame.IsMainThread())
        {
            SolverDispatcher.Post(() => TryResumeFullAutoForLive(reason));
            return true;
        }
        if (IsSearching || IsDeploying)
            return false;
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null
            || state == null
            || !CombatManager.Instance.IsInProgress
            || CombatManager.Instance.IsOverOrEnding
            || state.CurrentSide != CombatSide.Player)
        {
            return false;
        }

        _combat.AutomaticSearchPaused = false;
        _combat.AutomaticSearchPausedTurn = null;
        _combat.RouteFrozen = false;
        _liveLastStopReason = null;
        Entry.Logger.Info($"[CombatSolver/LiveAutoPilot] RESUME_FULL_AUTO reason={reason}");
        SetFullAuto(host, state, enabled: true);
        return _combat.FullAutoEnabled || IsSearching || IsDeploying;
    }

    private static bool ShouldEmitLiveSearchProgress()
        => Entry.IsLiveAutoPilotMode || CombatSolver.Api.LiveAutoPilotApi.HasSearchProgressSubscribers;

    private static RoomType? ResolveEffectiveCombatRoomType(CombatState state)
    {
        RoomType? encounterRoomType = state.Encounter?.RoomType;
        if (encounterRoomType == RoomType.Event)
            return RoomType.Event;
        if (state.RunState?.CurrentRoom is CombatRoom { ParentEventId: not null })
            return RoomType.Event;
        return encounterRoomType;
    }

    private static string FormatLiveRoomType(RoomType? roomType)
        => roomType switch
        {
            RoomType.Monster => "Monster",
            RoomType.Elite => "Elite",
            RoomType.Boss => "Boss",
            RoomType.Event => "Event",
            _ => "Unknown",
        };

    private static string ResolveEncounterTitleZh(CombatState state)
    {
        string? entry = state.Encounter?.Id.Entry;
        if (!string.IsNullOrWhiteSpace(entry))
        {
            string? loc = LocString.GetIfExists("encounters", entry + ".title")?.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(loc))
                return loc;
        }
        string? title = state.Encounter?.Title.GetFormattedText();
        if (!string.IsNullOrWhiteSpace(title))
            return title;
        return entry ?? string.Empty;
    }

    private static IReadOnlyDictionary<string, string> PreResolvePotionNamesZh(
        Player player,
        SolverDisplayNames displayNames)
    {
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        foreach (PotionModel potion in player.Potions)
        {
            string id = potion.Id.Entry;
            if (names.ContainsKey(id))
                continue;
            string? loc = LocString.GetIfExists("potions", id + ".title")?.GetFormattedText();
            names[id] = !string.IsNullOrWhiteSpace(loc)
                ? loc
                : displayNames.Potion(id);
        }
        return names;
    }

    internal static LiveSearchProgressTracker? BeginLiveSearchProgress(
        CombatState state,
        Player player,
        SolverDisplayNames displayNames,
        int turnNumber,
        SearchPolicySnapshot policy,
        BattleDamageSnapshot battleDamage)
    {
        if (!ShouldEmitLiveSearchProgress())
            return null;

        long liveSolveCeilingMs = (long)Math.Round(
            Math.Clamp(
                policy.MaxCombatSolveSeconds > 0d
                    ? policy.MaxCombatSolveSeconds
                    : SearchPolicySnapshot.DefaultMaxCombatSolveSeconds,
                SearchPolicySnapshot.MinMaxCombatSolveSeconds,
                SearchPolicySnapshot.MaxMaxCombatSolveSeconds) * 1000d);
        long baseBudgetMs = policy.BudgetOverrideMilliseconds is { } overrideMs
            ? Math.Max(1L, overrideMs)
            : (!policy.FixedBudget && policy.AdaptiveEscalationEnabled
                ? liveSolveCeilingMs
                : Math.Max(1L, policy.Profile.SoftTimeBudgetMilliseconds));
        long extendedBudgetMs = (!policy.FixedBudget
            && !policy.BudgetOverrideMilliseconds.HasValue
            && double.IsFinite(policy.UnwonExtendMaxSeconds)
            && policy.UnwonExtendMaxSeconds > 0d)
            ? Math.Max(baseBudgetMs, (long)Math.Round(
                Math.Clamp(policy.UnwonExtendMaxSeconds, 0d, SearchPolicySnapshot.MaxMaxCombatSolveSeconds) * 1000d))
            : baseBudgetMs;
        bool earlyStopEligible = policy.PostPassEarlyStopMaxHpLoss.HasValue
            || (!policy.FixedBudget
                && !policy.BudgetOverrideMilliseconds.HasValue
                && double.IsFinite(policy.WinStagnationStopSeconds)
                && policy.WinStagnationStopSeconds > 0d);

        LiveSearchProgressTracker tracker = new(
            searchId: Interlocked.Increment(ref _nextLiveSearchId),
            encounterId: state.Encounter?.Id.Entry ?? string.Empty,
            encounterTitleZh: ResolveEncounterTitleZh(state),
            roomType: FormatLiveRoomType(ResolveEffectiveCombatRoomType(state)),
            turnNumber: turnNumber,
            baseBudgetMs: baseBudgetMs,
            extendedBudgetMs: extendedBudgetMs,
            earlyStopEligible: earlyStopEligible,
            configuredDop: policy.MaxDegreeOfParallelism,
            priorBattleReviewedWorldlines: _combat.ReviewedWorldlinesTotal,
            battleHpLostSoFar: battleDamage.HpLostSoFar,
            rootPlayerMaxHp: player.Creature.MaxHp,
            potionNamesZh: PreResolvePotionNamesZh(player, displayNames));
        CombatSolver.Api.LiveSearchProgressSnapshot startSnapshot = tracker.BuildStartSnapshot(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            out long startSequence);
        CombatSolver.Api.LiveAutoPilotApi.PublishLiveSearchProgress(startSnapshot, startSequence);
        return tracker;
    }

    internal static void PublishLiveSearchDone(LiveSearchProgressTracker? tracker, SolverResult result)
    {
        if (tracker == null)
            return;
        if (tracker.TryBuildDoneSnapshot(
                result,
                _combat.ReviewedWorldlinesTotal,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out long sequence) is { } snapshot)
        {
            CombatSolver.Api.LiveAutoPilotApi.PublishLiveSearchProgress(snapshot, sequence);
        }
    }

    internal static void PublishLiveSearchTerminal(
        LiveSearchProgressTracker? tracker,
        string stopReason,
        string phaseTextZh)
    {
        if (tracker == null)
            return;
        if (tracker.TryBuildTerminalSnapshot(
                stopReason,
                phaseTextZh,
                _combat.ReviewedWorldlinesTotal,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out long sequence) is { } snapshot)
        {
            CombatSolver.Api.LiveAutoPilotApi.PublishLiveSearchProgress(snapshot, sequence);
        }
    }

    private static string FormatLiveActionSummary(PlanAction action)
    {
        string title = action.Kind == PlanActionKind.UsePotion
            ? SolverUiModelNames.Potion(action.PotionId, action.PotionTitle)
            : SolverUiModelNames.Card(action.CardId, action.CardUpgradeLevel, action.CardTitle);
        return string.IsNullOrWhiteSpace(action.TargetName)
            ? title
            : $"{title} -> {action.TargetName}";
    }

    private static void AssertMainThread()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("CombatSolver 的主线程控制器被后台线程调用。");
    }

    private sealed record PreparedInCombatRustKernelSearch(
        RustKernelLiveStateDto LiveState,
        int PriorBattleHpLost,
        InCombatRustHostMetadata HostMetadata,
        RustKernelPolicyDto Policy,
        int SearchBudgetMilliseconds);

    private static PreparedInCombatRustKernelSearch? PrepareInCombatRustKernel(
        int generation,
        CombatState state,
        int initialEncounterMonsterCount,
        SolverSettingsSnapshot settings,
        SearchPolicySnapshot searchPolicy,
        BattleDamageSnapshot battleDamage)
    {
        if (!SolverSettings.IsRustCombatKernelEnabled || !settings.UseRustCombatKernel)
        {
            InCombatSolverBackendState.RecordExclusion(
                generation,
                "user_disabled",
                "In-combat Rust combat kernel is disabled in settings.");
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_EXCLUDED generation={generation} " +
                "code=user_disabled detail=In-combat Rust combat kernel is disabled in settings.");
            return null;
        }

        RustKernelEligibilityResult hostResult = InCombatRustKernelEligibility.AssessHostEligibility(state);
        InCombatSolverBackendState.RecordHostEligibility(state, hostResult);
        if (!hostResult.IsEligible)
        {
            string code = hostResult.FailureCode ?? "ineligible";
            InCombatSolverBackendState.RecordExclusion(generation, code, hostResult.Detail);
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_EXCLUDED generation={generation} " +
                $"code={code} detail={hostResult.Detail}");
            return null;
        }

        if (!InCombatRustKernelBridge.HasInstalledBackendArtifact())
        {
            InCombatSolverBackendState.RecordExclusion(generation, "rust_kernel_absent", "Installed rust-kernel library was not found.");
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_EXCLUDED generation={generation} " +
                "code=rust_kernel_absent detail=Installed rust-kernel library was not found.");
            return null;
        }

        if (InCombatRustKernelBridge.IsCorrupt)
        {
            InCombatSolverBackendState.RecordFallback(generation, "rust_kernel_corrupt", "Installed rust-kernel previously failed activation.");
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                "code=rust_kernel_corrupt detail=Installed rust-kernel previously failed activation.");
            return null;
        }

        RustKernelEligibilityResult policyResult = InCombatRustKernelEligibility.AssessSearchPolicy(searchPolicy);
        if (!policyResult.IsEligible)
        {
            string code = policyResult.FailureCode ?? "policy_unsupported";
            InCombatSolverBackendState.RecordExclusion(generation, code, policyResult.Detail);
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_EXCLUDED generation={generation} " +
                $"code={code} detail={policyResult.Detail}");
            return null;
        }

        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("找不到本地玩家。");
        IReadOnlyList<(int Slot, string PotionId)> effectivePotions =
            InCombatRustKernelPolicyMapper.CaptureEffectivePotions(player);

        try
        {
            if (!InCombatRustKernelPolicyMapper.TryBuildPolicy(
                    SolverSettings.Current,
                    settings,
                    searchPolicy,
                    effectivePotions,
                    battleDamage.PotionsUsedSoFar,
                    out RustKernelPolicyDto? policyDto,
                    out int searchBudgetMs,
                    out string? policyReason)
                || policyDto is null)
            {
                InCombatSolverBackendState.RecordFallback(generation, "policy_unsupported", policyReason);
                Entry.Logger.Info(
                    $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                    $"code=policy_unsupported detail={policyReason}");
                return null;
            }

            (RustKernelLiveStateDto liveState, int priorBattleHpLost) =
                InCombatLiveStateCapturer.Capture(state, battleDamage);
            InCombatRustHostMetadata hostMeta =
                InCombatLiveStateCapturer.CaptureHostMetadata(state, initialEncounterMonsterCount);
            InCombatSolverBackendState.ClearExclusion(generation);
            return new PreparedInCombatRustKernelSearch(
                liveState,
                priorBattleHpLost,
                hostMeta,
                policyDto,
                searchBudgetMs);
        }
        catch (InCombatLiveCaptureUnsupportedException ex)
        {
            InCombatSolverBackendState.RecordFallback(generation, ex.FailureCode, ex.Message);
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code={ex.FailureCode} field={ex.FieldPath ?? "-"} detail={ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is MissingFieldException or KeyNotFoundException or InvalidDataException or InvalidOperationException or OverflowException)
        {
            string detail = ex.GetBaseException().Message;
            InCombatSolverBackendState.RecordFallback(generation, "live_capture_error", detail);
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code=live_capture_error detail={detail}");
            return null;
        }
    }

    private static bool TrySolveWithRustKernel(
        int generation,
        SolverSearchSession search,
        CombatRootSnapshot rootSnapshot,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot searchPolicy,
        PreparedInCombatRustKernelSearch prepared,
        CancellationToken token,
        out SolverResult? finalizedResult)
    {
        finalizedResult = null;
        Stopwatch rustClock = Stopwatch.StartNew();

        RustKernelAvailability availability =
            InCombatRustKernelBridge.EnsureActivated(out string? activationError);
        if (availability != RustKernelAvailability.Ready)
        {
            if (availability == RustKernelAvailability.CorruptOrIncompatible)
            {
                InCombatSolverBackendState.RecordFallback(generation, "rust_kernel_corrupt", activationError);
                Entry.Logger.Warn(
                    $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                    $"code=rust_kernel_corrupt detail={activationError}");
                SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            }
            return false;
        }

        int overallTimeoutMs = Math.Clamp(prepared.SearchBudgetMilliseconds + 5_000, 5_000, 620_000);
        InCombatRustHostMetadata meta = prepared.HostMetadata;
        var request = new RustKernelRequestDto(
            AbiVersion: RustKernelAbi.Version,
            RequestId: $"rust-incombat-{generation}-{Guid.NewGuid():N}",
            LiveState: prepared.LiveState,
            CharacterId: meta.CharacterId,
            Ascension: meta.Ascension,
            GameMode: meta.GameMode,
            DominionId: meta.DominionId,
            RunModelIds: meta.RunModelIds,
            EncounterIsWeak: meta.EncounterIsWeak,
            InitialEncounterMonsterCount: meta.InitialEncounterMonsterCount,
            TotalFloor: meta.TotalFloor,
            ActIndex: meta.ActIndex,
            MapCol: meta.MapCol,
            MapRow: meta.MapRow,
            PriorBattleHpLost: prepared.PriorBattleHpLost,
            SearchBudgetMilliseconds: prepared.SearchBudgetMilliseconds,
            OverallTimeoutMilliseconds: overallTimeoutMs,
            MaxDegreeOfParallelism: searchPolicy.MaxDegreeOfParallelism,
            Policy: prepared.Policy,
            PotionRewardReplacementHpCredit: searchPolicy.PredictPotionReward
                ? rootSnapshot.PotionRewardOutlook.ReplacementHpCredit
                : 0,
            IsNonFinalAct3Boss: rootSnapshot.EncounterRoomType == MegaCrit.Sts2.Core.Rooms.RoomType.Boss
                && meta.ActIndex >= 2
                && rootSnapshot.BossHpRelief == BossHpRelief.None,
            InitialBrightestFlameMaxHpSpent: rootSnapshot.InitialBrightestFlameMaxHpSpent,
            HasMurderousModifier: meta.HasMurderousModifier);

        InCombatSolverBackendState.BeginActiveRustKernel(generation, request.MaxDegreeOfParallelism);
        SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());

        using var rustTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        rustTimeoutCts.CancelAfter(overallTimeoutMs);

        RustKernelResponseDto response;
        search.SetRustKernelActive(true);
        try
        {
            response = InCombatRustKernelBridge.RunInCombatAsync(
                request,
                p =>
                {
                    PublishSearchProgress(search, new SolverProgress(
                        StartTurnNumber: rootSnapshot.StartTurnNumber,
                        CurrentTurnNumber: Math.Max(rootSnapshot.StartTurnNumber, p.MaxTurnReached),
                        CompletedTurnLayers: Math.Max(0, p.MaxTurnReached - rootSnapshot.StartTurnNumber),
                        PlayDepth: 0,
                        ExpandedNodes: (int)Math.Clamp(p.ExpandedNodes, 0L, int.MaxValue),
                        ReviewedWorldlines: p.TransitionCount ?? p.ExpandedNodes,
                        MaxNodes: prepared.Policy.MaxExpandedNodes,
                        FrontierNodes: 0,
                        EndedNodes: 0,
                        ElapsedMilliseconds: (long)Math.Max(0d, p.ElapsedMilliseconds),
                        Phase: p.ActivePhaseLabel ?? "RustKernel",
                        RequestBudgetMilliseconds: prepared.SearchBudgetMilliseconds));
                },
                rustTimeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            InCombatSolverBackendState.ClearActive(generation);
            throw new OperationCanceledException(token);
        }
        catch (OperationCanceledException) when (rustTimeoutCts.IsCancellationRequested)
        {
            string detail = $"Rust combat kernel exceeded overall timeout ({overallTimeoutMs} ms).";
            InCombatSolverBackendState.RecordFallback(generation, "rust_kernel_timeout", detail);
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code=rust_kernel_timeout detail={detail}");
            SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or InvalidDataException
            or System.Text.Json.JsonException
            or OverflowException
            or FormatException
            or NotSupportedException
            or ArgumentException)
        {
            string detail = ex.GetBaseException().Message;
            InCombatSolverBackendState.RecordFallback(generation, "rust_kernel_bridge_error", detail);
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code=rust_kernel_bridge_error detail={detail}");
            SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            return false;
        }
        finally
        {
            search.SetRustKernelActive(false);
        }

        if (!token.IsCancellationRequested
            && (rustTimeoutCts.IsCancellationRequested || response.Outcome == "TimedOut"))
        {
            string detail = response.Error ?? $"Rust combat kernel exceeded overall timeout ({overallTimeoutMs} ms).";
            InCombatSolverBackendState.RecordFallback(generation, "rust_kernel_timeout", detail);
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code=rust_kernel_timeout detail={detail}");
            SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            return false;
        }

        if (response.Outcome == "Cancelled" || token.IsCancellationRequested)
        {
            RustKernelResultDto? stoppedCandidate = response.Result ?? response.BestSoFar;
            if (search.StoppedByUser && stoppedCandidate is not null)
            {
                if (TryMaterializeRustResultSafe(
                        rootSnapshot,
                        displayNames,
                        battleDamage,
                        searchPolicy,
                        stoppedCandidate,
                        response.EffectiveDegreeOfParallelism,
                        rustClock.Elapsed,
                        out SolverResult? stoppedResult,
                        out string? stopFailCode,
                        out string? stopFailDetail)
                    && stoppedResult is not null)
                {
                    InCombatSolverBackendState.RecordRustKernelSuccess(generation, response.EffectiveDegreeOfParallelism);
                    SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
                    Entry.Logger.Info(
                        $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_STOPPED_BEST_ADOPTED generation={generation} " +
                        $"dop={response.EffectiveDegreeOfParallelism} nodes={stoppedResult.ExpandedNodes}");
                    finalizedResult = stoppedResult;
                    return true;
                }
                Entry.Logger.Info(
                    $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_STOPPED_BEST_REJECTED generation={generation} " +
                    $"code={stopFailCode ?? "rust_kernel_replay_mismatch"} detail={stopFailDetail}");
            }
            InCombatSolverBackendState.ClearActive(generation);
            throw new OperationCanceledException(token);
        }

        if (response.Outcome != "Succeeded" || response.Result is null)
        {
            string code = response.FailureCode ?? $"rust_kernel_{response.Outcome.ToLowerInvariant()}";
            string detail = response.Error ?? $"RustKernel ended with outcome {response.Outcome}.";
            InCombatSolverBackendState.RecordFallback(generation, code, detail);
            Entry.Logger.Info(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code={code} field={response.FieldPath ?? "-"} detail={detail}");
            SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            return false;
        }

        if (!TryMaterializeRustResultSafe(
                rootSnapshot,
                displayNames,
                battleDamage,
                searchPolicy,
                response.Result,
                response.EffectiveDegreeOfParallelism,
                rustClock.Elapsed,
                out SolverResult? materialized,
                out string? failCode,
                out string? failDetail)
            || materialized is null)
        {
            string code = failCode ?? "rust_kernel_replay_mismatch";
            InCombatSolverBackendState.RecordFallback(generation, code, failDetail);
            Entry.Logger.Warn(
                $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_FALLBACK generation={generation} " +
                $"code={code} detail={failDetail}");
            SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
            return false;
        }

        InCombatSolverBackendState.RecordRustKernelSuccess(generation, response.EffectiveDegreeOfParallelism);
        SolverDispatcher.Post(static () => SolverOverlay.RefreshControls());
        Entry.Logger.Info(
            $"[CombatSolver/InCombatRustKernel] RUST_KERNEL_INCOMBAT_SUCCEEDED generation={generation} " +
            $"dop={response.EffectiveDegreeOfParallelism} nodes={materialized.ExpandedNodes} " +
            $"elapsed_ms={response.TotalElapsedMilliseconds:F1}");
        finalizedResult = materialized;
        return true;
    }

    private static bool TryMaterializeRustResultSafe(
        CombatRootSnapshot rootSnapshot,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot searchPolicy,
        RustKernelResultDto rustResult,
        int effectiveDegreeOfParallelism,
        TimeSpan totalElapsed,
        out SolverResult? materialized,
        out string? failCode,
        out string? failDetail)
    {
        try
        {
            return InCombatRustKernelResultMaterializer.TryMaterialize(
                rootSnapshot,
                displayNames,
                battleDamage,
                searchPolicy,
                rustResult,
                effectiveDegreeOfParallelism,
                totalElapsed,
                out materialized,
                out failCode,
                out failDetail);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            materialized = null;
            failCode = "rust_kernel_materialize_error";
            failDetail = ex.GetBaseException().Message;
            return false;
        }
    }
}
