using CombatSolver.HotSearch;

namespace CombatSolver.Api;

public sealed record LiveAutoPilotCombatOptions(
    double InterActionDelaySeconds = 0.0,
    int MaxCombatSolveSeconds = 15,
    int SearchMaxDegreeOfParallelism = 4,
    bool FastAnimations = false,
    string? DeploymentSpeedMode = null)
{
    public bool UseRustCombatKernel { get; init; } = false;
    public int? NormalMaxCombatSolveSeconds { get; init; }
    public int? EliteMaxCombatSolveSeconds { get; init; }
    public int? BossMaxCombatSolveSeconds { get; init; }
    public int BossUnwonExtendMaxSeconds { get; init; } = 0;
    public int EliteUnwonExtendMaxSeconds { get; init; } = 0;
    public bool HallwayEarlyStopEnabled { get; init; } = false;
    public int NormalEarlyStopHpLoss { get; init; } = 0;
    public double NormalEarlyStopMinSeconds { get; init; } = 0.0;
    public double NormalWinStagnationSeconds { get; init; } = 0.0;
    public double EliteWinStagnationSeconds { get; init; } = 0.0;
    public double BossWinStagnationSeconds { get; init; } = 0.0;
    public double PaidPotionStagnationMultiplier { get; init; } = 1.5;
}

public sealed record LiveSearchProgressSnapshot(
    long SearchId,
    string State,
    string EncounterId,
    string EncounterTitleZh,
    string RoomType,
    int TurnNumber,
    int PassIndex,
    int PhaseKind,
    string PhaseTextZh,
    long ElapsedMs,
    long BaseBudgetMs,
    long ExtendedBudgetMs,
    long EffectiveBudgetMs,
    bool IsExtended,
    bool EarlyStopEligible,
    bool EarlyStopTriggered,
    int SearchDop,
    long ExpandedNodes,
    long ReviewedWorldlines,
    long BattleReviewedWorldlinesTotal,
    double WorldlinesPerSec,
    int FrontierNodes,
    long TranspositionPrunes,
    int ActiveTranspositionEntries,
    int CompletedTurnLayers,
    int PlayDepth,
    long CandidateVersion,
    bool HasCandidate,
    bool Won,
    bool Survives,
    bool OnlyDeathRoutesFound,
    int ProjectedBattleHpLost,
    int BattleHpLostSoFar,
    int ProjectedEndHp,
    int EndPlayerMaxHp,
    int EndEnemyHp,
    int CombatEndedTurn,
    int RouteTurn,
    int PaidPotionsUsed,
    int TotalPotionsUsed,
    IReadOnlyList<string> PlannedPotionIds,
    IReadOnlyList<string> PlannedPotionNamesZh,
    IReadOnlyList<string> PreviewActions,
    string StopReason,
    string BoundaryReason,
    long TimestampUnixMs);

public sealed record LiveCombatTelemetrySnapshot(
    bool CombatActive,
    int TurnNumber,
    bool IsPlayerTurn,
    bool IsSearching,
    bool IsDeploying,
    bool FullAutoEnabled,
    string StatusCode,
    string? LastStopReason,
    int? ProjectedBattleHpLost,
    int? ProjectedFinalTurn,
    IReadOnlyList<string> PlannedActionSummaries,
    long LastActionUtcMs);

public static class LiveAutoPilotApi
{
    private static readonly object ProgressGate = new();
    private static readonly List<LiveSearchProgressSnapshot> PendingProgressDispatches = new(4);
    private static long _highWaterSearchId;
    private static long _highWaterSeq;
    private static bool _highWaterTerminal;
    private static bool _dispatchingProgress;
    private static LiveSearchProgressSnapshot _latestProgress = CreateIdleSnapshot(0L);
    private static long _lastSubscriberErrorLogMs;

    public static bool IsLiveAutoPilotMode => Entry.IsLiveAutoPilotMode;

    public static event Action<LiveSearchProgressSnapshot>? SearchProgressChanged;

    internal static bool HasSearchProgressSubscribers => SearchProgressChanged != null;

    public static LiveSearchProgressSnapshot CaptureLiveSearchProgress()
        => Volatile.Read(ref _latestProgress);

    internal static LiveSearchProgressSnapshot CreateIdleSnapshot(long timestampUnixMs)
        => new(
            SearchId: 0L,
            State: "idle",
            EncounterId: string.Empty,
            EncounterTitleZh: string.Empty,
            RoomType: "Unknown",
            TurnNumber: 0,
            PassIndex: 0,
            PhaseKind: 0,
            PhaseTextZh: string.Empty,
            ElapsedMs: 0L,
            BaseBudgetMs: 0L,
            ExtendedBudgetMs: 0L,
            EffectiveBudgetMs: 0L,
            IsExtended: false,
            EarlyStopEligible: false,
            EarlyStopTriggered: false,
            SearchDop: 0,
            ExpandedNodes: 0L,
            ReviewedWorldlines: 0L,
            BattleReviewedWorldlinesTotal: 0L,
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
            BattleHpLostSoFar: 0,
            ProjectedEndHp: 0,
            EndPlayerMaxHp: 0,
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

    internal static void PublishLiveSearchProgress(LiveSearchProgressSnapshot snapshot, long sequence = 0L)
    {
        bool startDrain = false;
        lock (ProgressGate)
        {
            if (string.Equals(snapshot.State, "idle", StringComparison.Ordinal))
            {
                // Seal the current high-water search ID without lowering it so delayed ticks
                // from any prior search cannot resurrect "searching" or overwrite "idle".
                _highWaterSeq = long.MaxValue;
                _highWaterTerminal = true;
            }
            else
            {
                if (snapshot.SearchId <= 0L || snapshot.SearchId < _highWaterSearchId)
                    return;
                if (snapshot.SearchId == _highWaterSearchId)
                {
                    if (_highWaterTerminal || sequence <= _highWaterSeq)
                        return;
                }
                else
                {
                    _highWaterSearchId = snapshot.SearchId;
                }
                _highWaterSeq = sequence;
                _highWaterTerminal = string.Equals(snapshot.State, "done", StringComparison.Ordinal);
            }

            Volatile.Write(ref _latestProgress, snapshot);
            if (SearchProgressChanged != null)
            {
                int count = PendingProgressDispatches.Count;
                if (count > 0
                    && string.Equals(snapshot.State, "searching", StringComparison.Ordinal)
                    && string.Equals(PendingProgressDispatches[count - 1].State, "searching", StringComparison.Ordinal)
                    && PendingProgressDispatches[count - 1].SearchId == snapshot.SearchId)
                {
                    PendingProgressDispatches[count - 1] = snapshot;
                }
                else
                {
                    PendingProgressDispatches.Add(snapshot);
                }

                if (!_dispatchingProgress)
                {
                    _dispatchingProgress = true;
                    startDrain = true;
                }
            }
        }

        if (!startDrain)
            return;

        bool completed = false;
        try
        {
            while (true)
            {
                LiveSearchProgressSnapshot next;
                lock (ProgressGate)
                {
                    if (PendingProgressDispatches.Count == 0)
                    {
                        _dispatchingProgress = false;
                        completed = true;
                        return;
                    }
                    next = PendingProgressDispatches[0];
                    PendingProgressDispatches.RemoveAt(0);
                }
                InvokeProgressSubscribers(next);
            }
        }
        finally
        {
            if (!completed)
            {
                lock (ProgressGate)
                {
                    PendingProgressDispatches.Clear();
                    _dispatchingProgress = false;
                }
            }
        }
    }

    private static void InvokeProgressSubscribers(LiveSearchProgressSnapshot snapshot)
    {
        Action<LiveSearchProgressSnapshot>? handler = SearchProgressChanged;
        if (handler == null)
            return;
        foreach (Delegate subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<LiveSearchProgressSnapshot>)subscriber)(snapshot);
            }
            catch (Exception ex)
            {
                long nowMs = Environment.TickCount64;
                long prevMs = Volatile.Read(ref _lastSubscriberErrorLogMs);
                if (nowMs - prevMs >= 5_000L
                    && Interlocked.CompareExchange(ref _lastSubscriberErrorLogMs, nowMs, prevMs) == prevMs)
                {
                    Entry.Logger.Warn(
                        $"[CombatSolver/LiveAutoPilot] PROGRESS_SUBSCRIBER_ERROR type={ex.GetType().Name} message={ex.Message}");
                }
            }
        }
    }

    public static void ConfigureLiveSession(LiveAutoPilotCombatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Entry.IsLiveAutoPilotMode)
            return;

        double delaySeconds = ClampFinite(options.InterActionDelaySeconds, 0d, 3d, 0d);
        int maxSolveSeconds = Math.Clamp(
            options.MaxCombatSolveSeconds,
            SolverSettings.MinimumMaxCombatSolveSeconds,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        int? normalMaxSolveSeconds = ClampOptionalInt(
            options.NormalMaxCombatSolveSeconds,
            SolverSettings.MinimumMaxCombatSolveSeconds,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        int? eliteMaxSolveSeconds = ClampOptionalInt(
            options.EliteMaxCombatSolveSeconds,
            SolverSettings.MinimumMaxCombatSolveSeconds,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        int? bossMaxSolveSeconds = ClampOptionalInt(
            options.BossMaxCombatSolveSeconds,
            SolverSettings.MinimumMaxCombatSolveSeconds,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        int bossExtendMaxSeconds = Math.Clamp(
            options.BossUnwonExtendMaxSeconds,
            0,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        int eliteExtendMaxSeconds = Math.Clamp(
            options.EliteUnwonExtendMaxSeconds,
            0,
            SolverSettings.MaximumMaxCombatSolveSeconds);
        bool hallwayEarlyStopEnabled = options.HallwayEarlyStopEnabled;
        int normalEarlyStopHpLoss = Math.Clamp(options.NormalEarlyStopHpLoss, 0, 100);
        double normalEarlyStopMinSeconds = ClampFinite(options.NormalEarlyStopMinSeconds, 0d, 60d, 0d);
        double normalWinStagnationSeconds = ClampFinite(options.NormalWinStagnationSeconds, 0d, 60d, 0d);
        double eliteWinStagnationSeconds = ClampFinite(options.EliteWinStagnationSeconds, 0d, 120d, 0d);
        double bossWinStagnationSeconds = ClampFinite(options.BossWinStagnationSeconds, 0d, 300d, 0d);
        double paidPotionStagnationMultiplier = ClampFinite(options.PaidPotionStagnationMultiplier, 1.0d, 3.0d, 1.5d);
        int dop = Math.Clamp(
            options.SearchMaxDegreeOfParallelism,
            1,
            HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);
        SolverDeploymentFastMode fastMode = ResolveDeploymentSpeedMode(options.DeploymentSpeedMode, options.FastAnimations);

        SolverSettingsData liveSettings = SolverSettings.CreateLiveDefaults() with
        {
            SolverDisabled = false,
            AutomaticCalculationEnabled = true,
            UseRustCombatKernel = false,
            AutoEnableFullAuto = true,
            OnlineStatisticsEnabled = false,
            StopFullAutoOnCombatEnd = false,
            StopFullAutoOnDeathTurn = false,
            StopFullAutoOnWorseRecalculation = false,
            ShowActTransitionBossHpStrategyHint = false,
            ShowFinalBossHpStrategyHint = false,
            ShowSpeedXWarning = false,
            SearchCompletionNotificationsEnabled = false,
            PotionPolicy = SolverPotionPolicy.Smart,
            RelicStrategyEnabled = true,
            MaxCombatSolveSeconds = maxSolveSeconds,
            LiveNormalMaxCombatSolveSeconds = normalMaxSolveSeconds,
            LiveEliteMaxCombatSolveSeconds = eliteMaxSolveSeconds,
            LiveBossMaxCombatSolveSeconds = bossMaxSolveSeconds,
            LiveBossUnwonExtendMaxSeconds = bossExtendMaxSeconds,
            LiveEliteUnwonExtendMaxSeconds = eliteExtendMaxSeconds,
            LiveHallwayEarlyStopEnabled = hallwayEarlyStopEnabled,
            LiveNormalEarlyStopHpLoss = normalEarlyStopHpLoss,
            LiveNormalEarlyStopMinSeconds = normalEarlyStopMinSeconds,
            LiveNormalWinStagnationSeconds = normalWinStagnationSeconds,
            LiveEliteWinStagnationSeconds = eliteWinStagnationSeconds,
            LiveBossWinStagnationSeconds = bossWinStagnationSeconds,
            LivePaidPotionStagnationMultiplier = paidPotionStagnationMultiplier,
            SearchMaxDegreeOfParallelism = dop,
            DeploymentFastMode = fastMode,
            DeploymentInterActionDelaySeconds = delaySeconds,
        };

        SolverSettings.ApplyInMemoryOverride(liveSettings);
        SolverController.ApplyPersistentSettings(SolverSettings.Capture());
        Entry.Logger.Info(
            $"[CombatSolver/LiveAutoPilot] SESSION_CONFIGURED delay={delaySeconds:0.###} " +
            $"max_solve_sec={maxSolveSeconds} " +
            $"normal_sec={normalMaxSolveSeconds?.ToString() ?? "-"} " +
            $"elite_sec={eliteMaxSolveSeconds?.ToString() ?? "-"} " +
            $"boss_sec={bossMaxSolveSeconds?.ToString() ?? "-"} " +
            $"elite_extend_sec={eliteExtendMaxSeconds} " +
            $"boss_extend_sec={bossExtendMaxSeconds} " +
            $"hallway_early_stop={hallwayEarlyStopEnabled.ToString().ToLowerInvariant()} " +
            $"early_stop_hp={normalEarlyStopHpLoss} " +
            $"early_stop_min_sec={normalEarlyStopMinSeconds:0.###} " +
            $"normal_stag_sec={normalWinStagnationSeconds:0.###} " +
            $"elite_stag_sec={eliteWinStagnationSeconds:0.###} " +
            $"boss_stag_sec={bossWinStagnationSeconds:0.###} " +
            $"paid_stag_mult={paidPotionStagnationMultiplier:0.###} " +
            $"dop={dop} fast_mode={fastMode} " +
            $"use_rust={liveSettings.UseRustCombatKernel.ToString().ToLowerInvariant()}");
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static int? ClampOptionalInt(int? value, int min, int max)
        => value is { } actual ? Math.Clamp(actual, min, max) : null;

    private static SolverDeploymentFastMode ResolveDeploymentSpeedMode(string? mode, bool fastAnimations)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            return mode.Trim().ToLowerInvariant() switch
            {
                "instant" => SolverDeploymentFastMode.Instant,
                "fast" => SolverDeploymentFastMode.Fast,
                "normal" => SolverDeploymentFastMode.Normal,
                "followgame" or "follow_game" or "follow" => SolverDeploymentFastMode.FollowGame,
                _ => fastAnimations ? SolverDeploymentFastMode.Instant : SolverDeploymentFastMode.FollowGame,
            };
        }

        return fastAnimations ? SolverDeploymentFastMode.Fast : SolverDeploymentFastMode.FollowGame;
    }

    public static LiveCombatTelemetrySnapshot CaptureTelemetry()
        => SolverController.CaptureLiveTelemetry();

    public static bool TryResumeFullAuto(string reason)
        => SolverController.TryResumeFullAutoForLive(reason);
}
