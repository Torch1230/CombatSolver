using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;

namespace CombatSolver.HotSearch;

internal enum DeterministicStopKind
{
    None = 0,
    BaseNodeLimit = 1,
    ExtendedNodeLimit = 2,
    ExtendedFirstWin = 3,
    Stagnation = 4,
    HallwayEarlyStop = 5,
    SafetyWatchdog = 6,
}

internal sealed class HotSearchBudget
{
    private readonly Stopwatch _clock;
    private readonly long _baseSoftBudgetMs;
    private readonly long _maxExtendedBudgetMs;
    private readonly long _winStagnationMs;
    private readonly long _paidPotionStagnationMs;
    private readonly long _winStagnationMinMs;
    private readonly bool _detMode;
    private readonly long _safetyWatchdogMs;
    private readonly bool _detStagnationEnabled;
    private readonly int _detWinStagPasses;
    private readonly int _detPaidStagPasses;
    private readonly long _detWinStagNodes;
    private readonly long _detPaidStagNodes;
    private readonly long _detMinEarlyStopNodes;
    private readonly long _detBaseTotalNodes;
    private readonly long _detUnwonExtendTotalNodes;
    private readonly List<string>? _boundaryTrace;
    private long _softTimeBudgetMilliseconds;
    private long _detEffectiveTotalNodes;
    private long _detCommittedParents;
    private int _detFullPassCount;
    private int _detActiveFullPassOrdinal;
    private bool _detStagnationArmed;
    private bool _detHasSafeWin;
    private bool _detSafeWinUsedPaidPotion;
    private int _detLastSafeWinImproveFullPass;
    private long _detLastSafeWinImproveCommittedParents;
    private DeterministicStopKind _detStopKind;
    private int _watchdogHit;
    private int _hasVictory;
    private int _extended;
    private int _stagnationArmed;
    private int _hasSafeWinForStagnation;
    private int _safeWinUsedPaidPotion;
    private long _lastSafeWinImproveMs;
    private int _stagnationTriggered;
    public readonly CancellationToken CancellationToken;
    public readonly SearchInteractionState? Interaction;

    public HotSearchBudget(
        Stopwatch clock,
        long softTimeBudgetMilliseconds,
        CancellationToken cancellationToken,
        SearchInteractionState? interaction = null,
        long maxExtendedBudgetMilliseconds = 0,
        long winStagnationMilliseconds = 0,
        long paidPotionStagnationMilliseconds = 0,
        long winStagnationMinMilliseconds = 0,
        bool deterministicNodeMode = false,
        long safetyWatchdogMilliseconds = 0,
        bool deterministicStagnationEnabled = false,
        int deterministicWinStagnationPasses = 0,
        int deterministicPaidPotionStagnationPasses = 0,
        long deterministicWinStagnationNodes = 0,
        long deterministicPaidPotionStagnationNodes = 0,
        long deterministicMinNodesBeforeEarlyStop = 0,
        long deterministicBaseTotalNodes = 0,
        long deterministicUnwonExtendTotalNodes = 0,
        bool captureBoundaryTrace = false)
    {
        _clock = clock;
        _detMode = deterministicNodeMode;
        _baseSoftBudgetMs = Math.Max(1L, softTimeBudgetMilliseconds);
        _maxExtendedBudgetMs = _detMode ? _baseSoftBudgetMs : Math.Max(_baseSoftBudgetMs, maxExtendedBudgetMilliseconds);
        _softTimeBudgetMilliseconds = _baseSoftBudgetMs;
        _winStagnationMs = _detMode ? 0L : Math.Max(0L, winStagnationMilliseconds);
        _paidPotionStagnationMs = _detMode ? 0L : Math.Max(_winStagnationMs, paidPotionStagnationMilliseconds);
        _winStagnationMinMs = _detMode ? 0L : Math.Max(0L, winStagnationMinMilliseconds);
        _safetyWatchdogMs = _detMode ? Math.Max(0L, safetyWatchdogMilliseconds) : 0L;
        _detWinStagPasses = _detMode ? Math.Max(0, deterministicWinStagnationPasses) : 0;
        _detPaidStagPasses = _detMode
            ? (deterministicPaidPotionStagnationPasses > 0
                ? Math.Max(_detWinStagPasses, deterministicPaidPotionStagnationPasses)
                : _detWinStagPasses)
            : 0;
        _detWinStagNodes = _detMode ? Math.Max(0L, deterministicWinStagnationNodes) : 0L;
        _detPaidStagNodes = _detMode
            ? (deterministicPaidPotionStagnationNodes > 0
                ? Math.Max(_detWinStagNodes, deterministicPaidPotionStagnationNodes)
                : _detWinStagNodes)
            : 0L;
        _detStagnationEnabled = _detMode && deterministicStagnationEnabled
            && (_detWinStagPasses > 0 || _detWinStagNodes > 0 || _detPaidStagPasses > 0 || _detPaidStagNodes > 0);
        _detMinEarlyStopNodes = _detMode ? Math.Max(0L, deterministicMinNodesBeforeEarlyStop) : 0L;
        _detBaseTotalNodes = _detMode ? Math.Max(0L, deterministicBaseTotalNodes) : 0L;
        _detUnwonExtendTotalNodes = _detMode && _detBaseTotalNodes > 0L && deterministicUnwonExtendTotalNodes > _detBaseTotalNodes
            ? deterministicUnwonExtendTotalNodes
            : _detBaseTotalNodes;
        _detEffectiveTotalNodes = _detBaseTotalNodes;
        _boundaryTrace = _detMode && captureBoundaryTrace ? new List<string>(32) : null;
        CancellationToken = cancellationToken;
        Interaction = interaction;
    }

    public bool IsDeterministicNodeMode => _detMode;
    public bool IsDeterministicStagnationActive => _detStagnationEnabled;
    public DeterministicStopKind DetStopKind => _detStopKind;
    public bool IsDeterministicStopTriggered => _detMode && _detStopKind != DeterministicStopKind.None;
    public bool IsSafetyWatchdogTriggered => Volatile.Read(ref _watchdogHit) != 0;
    public long DeterministicCommittedParents => _detCommittedParents;
    public long DeterministicBaseTotalNodes => _detBaseTotalNodes;
    public long DeterministicEffectiveTotalNodes => _detEffectiveTotalNodes;
    public bool IsSafetyWatchdogExpired
    {
        get
        {
            if (!_detMode || _safetyWatchdogMs <= 0L)
                return false;
            if (Volatile.Read(ref _watchdogHit) != 0)
                return true;
            if (_clock.ElapsedMilliseconds >= _safetyWatchdogMs)
            {
                Volatile.Write(ref _watchdogHit, 1);
                if (_detStopKind == DeterministicStopKind.None)
                    _detStopKind = DeterministicStopKind.SafetyWatchdog;
                return true;
            }
            return false;
        }
    }

    public long BaseSoftBudgetMilliseconds => _baseSoftBudgetMs;
    public long MaxExtendedBudgetMilliseconds => _maxExtendedBudgetMs;
    // Strictly legacy wall-clock dynamic stop gate: never set under det_node_v1 so ParentBatchSize=32
    // mid-wave ProcessVictories cannot alter canonical wave boundaries or Plan B default-OFF parity.
    public bool HasDynamicStopConditions => !_detMode && (_maxExtendedBudgetMs > _baseSoftBudgetMs || _winStagnationMs > 0L);
    public long EffectiveSoftBudgetMilliseconds => Volatile.Read(ref _softTimeBudgetMilliseconds);
    public long SoftTimeBudgetMilliseconds => Volatile.Read(ref _softTimeBudgetMilliseconds);
    public bool IsExtended => Volatile.Read(ref _extended) != 0;
    public bool IsExtendedAndWon =>
        !_detMode
        && Volatile.Read(ref _extended) != 0
        && Volatile.Read(ref _hasVictory) != 0
        && _clock.ElapsedMilliseconds >= _baseSoftBudgetMs;
    public bool IsStagnationTriggered => Volatile.Read(ref _stagnationTriggered) != 0;
    public long ElapsedMilliseconds => _clock.ElapsedMilliseconds;
    public TimeSpan Elapsed => _clock.Elapsed;
    public bool IsCanceled => CancellationToken.IsCancellationRequested;
    public bool IsTakeoverRequested => Interaction?.CurrentTakeoverRequest != null;

    public void RecordBoundaryTrace(string entry)
        => _boundaryTrace?.Add(entry);

    public IReadOnlyList<string>? SnapshotBoundaryTrace()
        => _boundaryTrace == null ? null : _boundaryTrace.ToArray();

    public void BeginDeterministicPass(bool isFullPass)
    {
        if (!_detMode)
            return;
        _detActiveFullPassOrdinal = isFullPass ? _detFullPassCount + 1 : _detFullPassCount;
    }

    public void SyncDeterministicCommittedParents(long cumulativeCommittedParents)
    {
        if (!_detMode)
            return;
        _detCommittedParents = cumulativeCommittedParents;
    }

    public void CompleteDeterministicFullPass(long cumulativeCommittedParents, int completedFullPasses)
    {
        if (!_detMode)
            return;
        _detCommittedParents = cumulativeCommittedParents;
        _detFullPassCount = completedFullPasses;
        _detActiveFullPassOrdinal = completedFullPasses;
        if (_detStagnationEnabled && completedFullPasses >= 1)
            _detStagnationArmed = true;
    }

    public void MarkDeterministicHallwayEarlyStop()
    {
        if (_detMode && _detStopKind == DeterministicStopKind.None)
            _detStopKind = DeterministicStopKind.HallwayEarlyStop;
    }

    public DeterministicStopKind EvaluateDeterministicBoundary(
        bool allowStagnation,
        bool allowExtendedFirstWin,
        out bool justExtended,
        bool allowExtension = true)
    {
        justExtended = false;
        if (!_detMode)
            return DeterministicStopKind.None;
        if (IsSafetyWatchdogExpired)
        {
            _detStopKind = DeterministicStopKind.SafetyWatchdog;
            return _detStopKind;
        }
        if (_detStopKind != DeterministicStopKind.None)
            return _detStopKind;

        if (allowExtendedFirstWin
            && Volatile.Read(ref _extended) != 0
            && Volatile.Read(ref _hasVictory) != 0)
        {
            _detStopKind = DeterministicStopKind.ExtendedFirstWin;
            return _detStopKind;
        }

        if (_detEffectiveTotalNodes > 0L && _detCommittedParents >= _detEffectiveTotalNodes)
        {
            bool canExtend = _detUnwonExtendTotalNodes > _detEffectiveTotalNodes
                && _detCommittedParents < _detUnwonExtendTotalNodes
                && Volatile.Read(ref _hasVictory) == 0;
            if (canExtend)
            {
                if (!allowExtension)
                    return DeterministicStopKind.None;
                _detEffectiveTotalNodes = _detUnwonExtendTotalNodes;
                Volatile.Write(ref _extended, 1);
                justExtended = true;
            }
            else
            {
                _detStopKind = Volatile.Read(ref _extended) != 0
                    ? DeterministicStopKind.ExtendedNodeLimit
                    : DeterministicStopKind.BaseNodeLimit;
                return _detStopKind;
            }
        }

        if (allowStagnation && _detStagnationEnabled && _detStagnationArmed && _detHasSafeWin)
        {
            int reqPasses = _detSafeWinUsedPaidPotion ? _detPaidStagPasses : _detWinStagPasses;
            long reqNodes = _detSafeWinUsedPaidPotion ? _detPaidStagNodes : _detWinStagNodes;
            // Explicit positive-threshold guard: (0 && 0) can never trigger stopping.
            if ((reqPasses > 0 || reqNodes > 0)
                && _detCommittedParents >= _detMinEarlyStopNodes
                && (reqPasses <= 0 || (_detFullPassCount - _detLastSafeWinImproveFullPass) >= reqPasses)
                && (reqNodes <= 0 || (_detCommittedParents - _detLastSafeWinImproveCommittedParents) >= reqNodes))
            {
                Volatile.Write(ref _stagnationTriggered, 1);
                _detStopKind = DeterministicStopKind.Stagnation;
                return _detStopKind;
            }
        }

        return DeterministicStopKind.None;
    }

    public void NotifyVictory()
        => Volatile.Write(ref _hasVictory, 1);

    public void ArmStagnationAfterPass()
    {
        if (!_detMode && _winStagnationMs > 0L)
            Volatile.Write(ref _stagnationArmed, 1);
    }

    public void NotifySafeWinImprovement(bool usedPaidPotion)
    {
        if (_detMode)
        {
            if (!_detStagnationEnabled)
                return;
            _detLastSafeWinImproveFullPass = _detActiveFullPassOrdinal;
            _detLastSafeWinImproveCommittedParents = _detCommittedParents;
            _detSafeWinUsedPaidPotion = usedPaidPotion;
            _detHasSafeWin = true;
            Volatile.Write(ref _stagnationTriggered, 0);
            if (_detStopKind == DeterministicStopKind.Stagnation)
                _detStopKind = DeterministicStopKind.None;
            return;
        }
        if (_winStagnationMs <= 0L)
            return;
        // Write timestamp and paid-potion flag before arming _hasSafeWinForStagnation,
        // and advance timestamp before clearing paid-potion so a paid->unpaid drop cannot
        // momentarily compare a stale timestamp against the shorter threshold.
        Volatile.Write(ref _lastSafeWinImproveMs, _clock.ElapsedMilliseconds);
        Volatile.Write(ref _safeWinUsedPaidPotion, usedPaidPotion ? 1 : 0);
        Volatile.Write(ref _hasSafeWinForStagnation, 1);
        Volatile.Write(ref _stagnationTriggered, 0);
    }

    public bool CheckStagnationExpired()
    {
        if (_detMode)
            return _detStopKind == DeterministicStopKind.Stagnation;
        if (_winStagnationMs <= 0L)
            return false;
        if (Volatile.Read(ref _stagnationTriggered) != 0)
            return true;
        if (Volatile.Read(ref _stagnationArmed) == 0
            || Volatile.Read(ref _hasSafeWinForStagnation) == 0)
        {
            return false;
        }
        long requiredMs = Volatile.Read(ref _safeWinUsedPaidPotion) != 0
            ? _paidPotionStagnationMs
            : _winStagnationMs;
        if (requiredMs <= 0L)
            return false;
        long elapsed = _clock.ElapsedMilliseconds;
        if (elapsed < _winStagnationMinMs)
            return false;
        if (elapsed - Volatile.Read(ref _lastSafeWinImproveMs) < requiredMs)
            return false;
        Volatile.Write(ref _stagnationTriggered, 1);
        return true;
    }

    public bool IsTimeExpired
    {
        get
        {
            // Under det_node_v1, BudgetOverrideMilliseconds never trips wall-clock expiry;
            // only the separate safety watchdog aborts runaway hangs.
            if (_detMode)
                return IsSafetyWatchdogExpired;
            if (IsExtendedAndWon)
                return true;
            if (CheckStagnationExpired())
                return true;
            long elapsed = _clock.ElapsedMilliseconds;
            long current = Volatile.Read(ref _softTimeBudgetMilliseconds);
            if (elapsed < current)
                return false;
            if (_maxExtendedBudgetMs > current && Volatile.Read(ref _hasVictory) == 0)
            {
                long prev = Interlocked.CompareExchange(
                    ref _softTimeBudgetMilliseconds,
                    _maxExtendedBudgetMs,
                    current);
                if (prev == current || Volatile.Read(ref _softTimeBudgetMilliseconds) > current)
                {
                    Volatile.Write(ref _extended, 1);
                    if (Volatile.Read(ref _hasVictory) != 0)
                        return true;
                    return elapsed >= _maxExtendedBudgetMs;
                }
            }
            return elapsed >= Volatile.Read(ref _softTimeBudgetMilliseconds);
        }
    }
}

internal sealed class HotSafeWinTracker(in HotSearchPolicy rootPolicy, HotSearchBudget budget)
{
    private readonly HotSearchPolicy _rootPolicy = rootPolicy;
    private readonly HotSearchBudget _budget = budget;
    private bool _hasBest;
    private HotRouteKey _bestKey;

    public void ObserveKey(in HotRouteKey globalKey)
    {
        if (!globalKey.Won || !globalKey.Survives || globalKey.DeathSaveUseCount != 0)
            return;
        if (!HotPotionPolicy.SatisfiesHardConstraints(in globalKey, in _rootPolicy))
            return;
        if (!_hasBest || HotRouteQuality.IsBetterAcrossMembers(in globalKey, in _bestKey, in _rootPolicy))
        {
            _hasBest = true;
            _bestKey = globalKey;
            _budget.NotifySafeWinImprovement(globalKey.OptionalPaidPotionCount > 0);
        }
    }

    public void ObserveArenaNode(HotNodeArena nodeArena, int nodeId)
    {
        if (nodeId < 0)
            return;
        ref readonly HotSearchNode node = ref nodeArena.GetRef(nodeId);
        HotRouteKey globalKey = HotRouteQuality.Capture(in node, in _rootPolicy);
        ObserveKey(in globalKey);
    }
}

internal readonly record struct HotPassOutcome(
    int BestNodeId,
    HotRouteKey BestKey,
    bool HasBest,
    bool HasVictory,
    bool HasCompletedTurnOngoing,
    int CompletedOngoingTurn,
    bool IsMidTurnFallback,
    bool OnlyDeathRoutes,
    SearchStopReason StopReason,
    bool CapacityBounded,
    SearchBoundaryReason BoundaryReason,
    int SearchedTurns,
    int PrimaryIncumbentUpdates,
    int PeakTranspositionCount,
    int PeakStandPatCacheCount,
    HotWaveStats Stats,
    HotRolloutStats RolloutStats,
    TimeSpan Elapsed,
    int Gen0,
    int Gen1,
    int Gen2,
    TimeSpan GcPause,
    bool WasLosslesslyExhausted = false,
    bool IsNoVictoryExhausted = false,
    int BestExtraTurnT1NodeId = -1,
    HotTrackUpperBound ProvableZeroPaidUpperBound = default,
    HotTrackUpperBound ProvablePaidUpperBound = default,
    HotTrackUpperBound DroppedZeroPaidUpperBound = default,
    HotTrackUpperBound DroppedPaidUpperBound = default,
    bool DroppedAnyUnprovenWin = false,
    bool HardPotionConstraintBypassedByPrePlayVictory = false,
    int PeakNodeArenaCount = 0,
    int PeakChoiceArenaCount = 0);

/// <summary>Runs the bounded search prefix and deterministic portfolio under one request deadline.</summary>
internal static class HotSearchCoordinator
{
    private const int DefaultMaxSearchTurns = 28;
    private const int BossExtendedMaxSearchTurns = 40;
    private const int BossExtensionStallWindow = 4;
    private const int BossLateSearchStartLayer = DefaultMaxSearchTurns - BossExtensionStallWindow;
    private const int StandPatTopK = 16;
    private const int ParentBatchSize = 32;
    private const int RolloutBatchSize = 16;
    private const long PackedStateCompactionThreshold = 192L * 1024 * 1024;

    // Exact 1 MiB power-of-2 ArrayPool slab (blockPayloadBytes + MaxPackedStateBytes == 1,048,576)
    // eliminating 2x LOH rounding waste from default 2 MiB + 17 KiB -> 4 MiB rents.
    private const int MainStateArenaPayloadBytes = (1024 * 1024) - HotLimits.MaxPackedStateBytes;

    // 3-Stage Outcome-Driven Adaptive Escalation Schedule (#283 Plan A + #301/#314 RSS & W=240 tuning + Wave 3 rescue portfolio)
    private const int Stage1AdaptiveWidth = 96;
    private const int Stage1AdaptiveNodes = 150_000;
    private const int Stage1RolloutHorizon = 4;

    private const int Stage2AdaptiveWidth = 240;
    private const int Stage2AdaptiveNodes = 320_000;
    private const int Stage2RolloutHorizon = 6;

    private const int Stage3AdaptiveWidth = 320;
    private const int Stage3AdaptiveNodes = 500_000;
    internal delegate void RouteFoundCallback(int nodeId, in HotRouteKey key, in HotWaveStats stats);

    internal sealed class HotLivePreviewState(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        Stopwatch requestClock,
        HotSearchBudget budget,
        int effectiveDop,
        Action<SolverProgress> progressCallback)
    {
        private readonly HotSearchPolicy _hotPolicy = hotPolicy;
        private readonly HotSearchBudget _budget = budget;
        private readonly int _effectiveDop = effectiveDop;
        private bool _hasBest;
        private HotRouteKey _bestKey;
        private bool _bestWon;
        private bool _bestCompletedOngoing;
        private int _bestCompletedTurn = -1;
        private int _candidateVersion;
        private long _lastMaterializeMs = -HotSearchConstants.ProgressUiIntervalMilliseconds;
        private long _lastProgressPublishMs = -HotSearchConstants.ProgressScalarIntervalMilliseconds;
        private SearchPhaseKind _lastPublishedPhaseKind = SearchPhaseKind.None;
        private int _lastPublishedFocusTurn = -1;
        private bool _lastPublishedExtended;
        private SolverResult? _cachedResult;
        private SolverInterimResult? _cachedInterim;
        private SolverCurrentTurnPreview? _cachedCurrentTurnPreview;
        private SolverSpeculativeRoutePreview? _cachedSpeculativePreview;
        private SolverRouteAdoptionSeed? _cachedAdoptionSeed;

        public bool HasBest => _hasBest;
        public bool HasUnpublishedExtension => _budget.IsExtended && !_lastPublishedExtended;
        public bool IsMaterializeDue(long nowMs)
            => nowMs - _lastMaterializeMs >= HotSearchConstants.ProgressUiIntervalMilliseconds;

        public SolverResult? TryMaterializeCurrentTurnAdoption()
            => _cachedResult?.CloneForAdoption(SolverResultScope.CurrentTurnAdoption);

        private bool IsStrictlyBetterCandidate(
            in HotRouteKey candKey,
            bool candWon,
            bool candCompletedOngoing,
            int candCompletedTurn)
        {
            if (!HotPotionPolicy.SatisfiesHardConstraints(in candKey, in _hotPolicy))
                return false;
            if (!_hasBest)
                return true;
            if (candWon || _bestWon)
            {
                if (candWon != _bestWon)
                    return candWon;
                return HotRouteQuality.IsBetterAcrossMembers(in candKey, in _bestKey, in _hotPolicy);
            }
            if (candCompletedOngoing != _bestCompletedOngoing)
                return candCompletedOngoing;
            if (candCompletedOngoing && candKey.Survives && _bestKey.Survives
                && candCompletedTurn != _bestCompletedTurn)
            {
                return candCompletedTurn > _bestCompletedTurn;
            }
            return HotRouteQuality.IsBetterAcrossMembers(in candKey, in _bestKey, in _hotPolicy);
        }

        private bool StoreMaterialized(
            SolverResult materialized,
            in HotRouteKey globalKey,
            bool won,
            bool completedOngoing,
            int completedTurn)
        {
            if (materialized.BestNode.Actions.Count == 0)
                return false;
            SolverSpeculativeRoutePreview speculative = SolverSpeculativeRoutePreview.FromResult(
                materialized,
                _candidateVersion + 1);
            if (speculative.Turns.Count == 0)
                return false;
            int version = ++_candidateVersion;
            SolverCurrentTurnPreview currentTurn = SolverCurrentTurnPreview.FromResult(materialized, version);
            SolverResult template = materialized;
            SolverRouteAdoptionSeed seed = new(
                version,
                template.BestNode.Actions,
                () => template.CloneForAdoption(SolverResultScope.RouteAdoption));
            _hasBest = true;
            _bestKey = globalKey;
            _bestWon = won;
            _bestCompletedOngoing = completedOngoing;
            _bestCompletedTurn = completedTurn;
            _cachedResult = template;
            _cachedInterim = HotRouteQuality.ToInterimResult(in globalKey, in _hotPolicy) with
            {
                OnlyDeathRoutesFound = materialized.OnlyDeathRoutesFound,
            };
            _cachedCurrentTurnPreview = currentTurn;
            _cachedSpeculativePreview = speculative;
            _cachedAdoptionSeed = seed;
            _lastMaterializeMs = requestClock.ElapsedMilliseconds;
            return true;
        }

        public bool TryPromoteFromResult(
            SolverResult materialized,
            in HotRouteKey globalKey,
            bool won,
            bool completedOngoing,
            int completedTurn)
        {
            if (!IsStrictlyBetterCandidate(in globalKey, won, completedOngoing, completedTurn))
                return false;
            return StoreMaterialized(materialized, in globalKey, won, completedOngoing, completedTurn);
        }

        public bool TryPromoteFromArena(
            HotNodeArena nodeArena,
            int nodeId,
            bool won,
            bool completedOngoing,
            int completedTurn,
            bool onlyDeathRoutes,
            SearchBoundaryReason boundaryReason,
            in HotWaveStats stats,
            HotTranspositionTable tt,
            long totalExpandedNow,
            long totalTransitionsNow,
            long totalChoicesNow,
            long totalAllocatedNow,
            bool forceImmediate)
        {
            if (nodeId < 0)
                return false;
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nodeId);
            HotRouteKey globalKey = HotRouteQuality.Capture(in node, in _hotPolicy);
            if (!IsStrictlyBetterCandidate(in globalKey, won, completedOngoing, completedTurn))
                return false;

            long nowMs = requestClock.ElapsedMilliseconds;
            bool firstEver = !_hasBest;
            bool firstWin = won && !_bestWon;
            bool materialQualityJump = _hasBest && (
                (won && !_bestWon)
                || (won == _bestWon && globalKey.ProjectedBattleHpLost < _bestKey.ProjectedBattleHpLost)
                || (won == _bestWon && globalKey.OptionalPaidPotionCount < _bestKey.OptionalPaidPotionCount));
            if (!forceImmediate && !firstEver && !firstWin && !materialQualityJump
                && nowMs - _lastMaterializeMs < HotSearchConstants.ProgressUiIntervalMilliseconds)
            {
                return false;
            }

            HotStepTrace trace = HotStepTrace.ExtractFromArena(nodeArena, nodeId, _hotPolicy.StartTurnNumber);
            if (trace.IsEmpty)
                return false;

            int searchedTurns = Math.Max(1, (int)globalKey.RouteTurn - _hotPolicy.StartTurnNumber + 1);
            HotMaterializeMetrics metrics = new(
                ExpandedNodes: stats.ExpandedParents,
                TotalExpandedNodes: totalExpandedNow,
                TransitionCount: stats.Transitions,
                TotalTransitionCount: totalTransitionsNow,
                ChoiceBranchesEvaluated: stats.ChoiceBranches,
                TotalChoiceBranchesEvaluated: totalChoicesNow,
                DuplicateCardBranchesPruned: stats.DuplicateCardsPruned,
                TranspositionBranchesPruned: stats.TranspositionPrunes,
                PrimaryIncumbentBranchesPruned: stats.IncumbentPrunes,
                PrimaryIncumbentUpdates: 0,
                StandPatProbes: stats.StandPatProbes,
                EndTurnPrefixCaptures: stats.EndTurnPrefixCaptures,
                EndTurnPrefixReuses: stats.EndTurnPrefixReuses,
                ParallelExpansionWaves: stats.ParallelWaves,
                ParallelExpansionWorkItems: stats.ParallelWorkItems,
                MaxParallelExpansionConcurrency: stats.MaxConcurrency,
                TranspositionCount: tt.ActiveEntryCount,
                TranspositionLimitBypasses: tt.LimitBypasses,
                StandPatCacheCount: 0,
                SearchedTurns: searchedTurns,
                BoundaryReason: won ? SearchBoundaryReason.None : boundaryReason,
                OnlyDeathRoutesFound: onlyDeathRoutes,
                WorkerAllocatedBytes: stats.WorkerAllocatedBytes,
                TotalWorkerAllocatedBytes: totalAllocatedNow,
                Gen0Collections: 0,
                Gen1Collections: 0,
                Gen2Collections: 0,
                GcPauseDuration: TimeSpan.Zero,
                Elapsed: requestClock.Elapsed,
                TotalSearchElapsed: requestClock.Elapsed,
                PotionHpSaved: 0,
                PotionHpRequired: globalKey.OptionalPotionStrategicCost,
                PotionBranchesRejected: 0,
                WasLosslesslyExhausted: false,
                StopReason: SearchStopReason.None);
            SolverResult materialized = HotPlanMaterializer.MaterializeFromSteps(
                root,
                displayNames,
                battleDamage,
                policy,
                rootBundle,
                in _hotPolicy,
                rootPotionCosts,
                trace.Actions,
                trace.Choices,
                in globalKey,
                in metrics);
            return StoreMaterialized(materialized, in globalKey, won, completedOngoing, completedTurn);
        }

        public void PublishProgress(
            int currentTurn,
            int completedTurnLayers,
            int playDepth,
            int expandedNodes,
            long reviewedWorldlines,
            int maxNodes,
            int frontierNodes,
            int endedNodes,
            string phaseLabel,
            SearchPhaseKind phaseKind,
            int phaseFocusTurn,
            int requestBudgetMs,
            SolverInterimResult? fallbackInterim,
            bool force,
            int passIndex = 0,
            long transpositionPrunes = 0,
            int activeTranspositionEntries = 0)
        {
            long nowMs = requestClock.ElapsedMilliseconds;
            bool extendedNow = _budget.IsExtended;
            bool extendedFlipped = extendedNow && !_lastPublishedExtended;
            bool phaseChanged = phaseKind != _lastPublishedPhaseKind || phaseFocusTurn != _lastPublishedFocusTurn;
            if (!force && !phaseChanged && !extendedFlipped
                && nowMs - _lastProgressPublishMs < HotSearchConstants.ProgressScalarIntervalMilliseconds)
            {
                return;
            }
            _lastProgressPublishMs = nowMs;
            _lastPublishedPhaseKind = phaseKind;
            _lastPublishedFocusTurn = phaseFocusTurn;
            _lastPublishedExtended = extendedNow;
            long effectiveBudgetMs = _budget.EffectiveSoftBudgetMilliseconds;
            progressCallback(new SolverProgress(
                StartTurnNumber: _hotPolicy.StartTurnNumber,
                CurrentTurnNumber: currentTurn,
                CompletedTurnLayers: completedTurnLayers,
                PlayDepth: playDepth,
                ExpandedNodes: expandedNodes,
                ReviewedWorldlines: reviewedWorldlines,
                MaxNodes: maxNodes,
                FrontierNodes: frontierNodes,
                EndedNodes: endedNodes,
                ElapsedMilliseconds: nowMs,
                Phase: phaseLabel,
                CurrentBestResult: _cachedInterim ?? fallbackInterim,
                CurrentTurnPreview: _cachedCurrentTurnPreview,
                SpeculativeRoutePreview: _cachedSpeculativePreview,
                RouteAdoptionSeed: _cachedAdoptionSeed,
                RequestBudgetMilliseconds: (int)Math.Min(int.MaxValue, effectiveBudgetMs > 0 ? effectiveBudgetMs : requestBudgetMs),
                PhaseKind: phaseKind,
                PhaseFocusTurn: phaseFocusTurn)
            {
                PassIndex = passIndex,
                BaseBudgetMilliseconds = _budget.BaseSoftBudgetMilliseconds,
                MaxExtendedBudgetMilliseconds = _budget.MaxExtendedBudgetMilliseconds,
                EffectiveBudgetMilliseconds = effectiveBudgetMs,
                IsExtended = extendedNow,
                EffectiveDop = _effectiveDop,
                TranspositionPrunes = transpositionPrunes,
                ActiveTranspositionEntries = activeTranspositionEntries,
            });
        }
    }

    internal static int PortfolioWidthCeiling(long budgetMs) => budgetMs <= 5_000
        ? HotSearchConstants.MaxBeamWidth
        : 1_920;

    internal static (int Boundary, int MidTurn) EarlyWidths(int beamWidth)
    {
        int ceiling = beamWidth <= HotSearchConstants.MaxBeamWidth
            ? HotSearchConstants.MaxBeamWidth
            : (beamWidth <= 1_920 ? Math.Min(1_920, beamWidth * 5 / 4) : beamWidth);
        return (Math.Min(ceiling, beamWidth * 3 / 2), Math.Min(ceiling, beamWidth * 5 / 4));
    }

    internal static bool CanWidenZeroPaid(bool allowPaid, SolverPotionPolicy configuredPolicy,
        ushort forcedSlotMask, bool priorPaidUse, int incumbentPaidUses)
        => allowPaid && incumbentPaidUses > 0 && configuredPolicy != SolverPotionPolicy.RequireAtLeastOne
            && forcedSlotMask == 0 && !priorPaidUse;

    internal static bool CanCertifyPortfolioPass(
        bool wasLosslesslyExhausted,
        bool paidPotions,
        bool portfolioAllowsPaid,
        bool allowPaid)
        => wasLosslesslyExhausted && (allowPaid || (!paidPotions && !portfolioAllowsPaid));

    internal static bool ShouldMarkPracticalAfterStage3Widen(
        SearchStopReason stage3MemberStop,
        bool smallTreeWin)
        => smallTreeWin && stage3MemberStop != SearchStopReason.TimeLimit;

    internal static bool IsPrefixPruned(in HotWaveStats stats)
        => stats.HitBeamLimit || stats.HitPileChoiceLimit || stats.HitHandChoiceLimit || stats.BranchTruncations > 0;

    internal static bool HasZeroCostOptionalPotions(in HotSearchPolicy originalPolicy)
        => originalPolicy.ZeroCostOptionalPotionCount > 0
            || originalPolicy.CanGenerateRockAtTurnSetup
            || ((originalPolicy.HasAlchemizeInDeck || originalPolicy.HasForcedEntropicBrew) && !originalPolicy.HasSozu)
            || originalPolicy.HasRootCombatGeneratedPotion;

    /// <summary>
    /// Derives global <c>ZeroPaid</c> track coverage strictly from the original root <paramref name="originalPolicy"/>
    /// (never from a restricted member policy), preventing a strict 0-potion pass from exporting a ceiling that
    /// omits zero-carry potions such as <c>POTION_SHAPED_ROCK</c>.
    /// </summary>
    internal static bool DoesPassCoverGlobalZeroPaidTrack(
        in HotSearchPolicy originalPolicy,
        bool allowFree,
        bool allowForced,
        int maxPotionUses,
        bool isRestrictedPass,
        bool hasCheckpointSeed)
    {
        if (hasCheckpointSeed || isRestrictedPass)
            return false;
        if (!allowForced && originalPolicy.HasForcedDirectives)
            return false;
        bool hasZeroCostOpt = HasZeroCostOptionalPotions(in originalPolicy);
        if (!allowFree && hasZeroCostOpt)
            return false;
        if (maxPotionUses >= 0)
        {
            return maxPotionUses == 0
                && !hasZeroCostOpt
                && !originalPolicy.HasForcedDirectives
                && !originalPolicy.HasHardPotionConstraint;
        }
        return true;
    }

    internal static bool DoesPassCoverGlobalPaidTrack(
        in HotSearchPolicy originalPolicy,
        bool allowPaid,
        bool allowFree,
        bool allowForced,
        int maxPotionUses,
        bool isRestrictedPass,
        bool hasCheckpointSeed)
    {
        if (hasCheckpointSeed || isRestrictedPass || !allowPaid || maxPotionUses >= 0)
            return false;
        if (!allowForced && originalPolicy.HasForcedDirectives)
            return false;
        if (!allowFree && HasZeroCostOptionalPotions(in originalPolicy))
            return false;
        return true;
    }

    internal static bool CanCertifyLosslessExhaustion(
        bool isRestrictedPass,
        bool isNoOpPotionCertBlocked,
        bool stoppedByExternalBound,
        bool anyLossyTruncation,
        bool anyTurnHitPerTurnNodeCap,
        SearchStopReason horizonStopReason,
        bool stopTargetReached,
        bool capacityBounded,
        SearchBoundaryReason boundaryReason,
        bool hasVictory,
        bool hasBestFallback,
        bool hadExternalIncumbent,
        in HotWaveStats stats)
        => !isRestrictedPass
            && !isNoOpPotionCertBlocked
            && !stoppedByExternalBound
            && !anyLossyTruncation
            && !anyTurnHitPerTurnNodeCap
            && horizonStopReason == SearchStopReason.None
            && !stopTargetReached
            && !capacityBounded
            && boundaryReason == SearchBoundaryReason.None
            && stats.ActionLimitTruncations == 0
            && stats.BranchTruncations == 0
            && stats.DuplicateCardsPruned == 0
            && stats.NoOpPotionsPruned == 0
            && stats.FingerprintOnlyTranspositionPrunes == 0
            && stats.UnverifiedChoicePrunes == 0
            && (stats.IncumbentPrunes == 0 ? (hasVictory || hasBestFallback) : (hasVictory || hadExternalIncumbent));

    internal static bool CanCertifyNoVictoryExhaustion(
        bool isRestrictedPass,
        bool hasVictory,
        bool anyLossyTruncation,
        bool anyTurnHitPerTurnNodeCap,
        bool enableStructuralDedup,
        bool enableEnhancedRetention,
        SearchStopReason horizonStopReason,
        bool stopTargetReached,
        bool capacityBounded,
        SearchBoundaryReason boundaryReason,
        bool hasBestFallback,
        in HotWaveStats stats,
        bool droppedAnyUnprovenWin = false)
        => !isRestrictedPass
            && !hasVictory
            && !anyLossyTruncation
            && !droppedAnyUnprovenWin
            && !anyTurnHitPerTurnNodeCap
            && !stats.HitBeamLimit
            && !stats.HitParentLimit
            && !enableStructuralDedup
            && !enableEnhancedRetention
            && horizonStopReason == SearchStopReason.None
            && !stopTargetReached
            && !capacityBounded
            && boundaryReason == SearchBoundaryReason.None
            && stats.ActionLimitTruncations == 0
            && stats.BranchTruncations == 0
            && stats.DuplicateCardsPruned == 0
            && stats.NoOpPotionsPruned == 0
            && stats.FingerprintOnlyTranspositionPrunes == 0
            && stats.UnverifiedChoicePrunes == 0
            && stats.IncumbentPrunes == 0
            && hasBestFallback;

    internal readonly record struct HotSuffixJobKey(
        HotHash128 Hash,
        ushort PotionMask,
        int PotionCost,
        bool AllowPaid,
        HotEvalMode Mode,
        int BeamWidth,
        bool EnhancedRetention,
        bool NoRoll,
        bool RelaxZero,
        int MinPotTurn,
        int NodeQuota,
        int TurnHorizon);

    internal static HotSuffixJobKey BuildSuffixJobKey(
        in HotHash128 stateHash,
        ushort potionMask,
        int potionStrategicCost,
        bool allowPaid,
        HotEvalMode mode,
        int beamWidth,
        bool enhancedRetention,
        bool disableTurnBoundaryRollouts,
        bool relaxZeroPotion,
        int minPaidPotionTurn,
        int nodeQuota,
        int turnHorizon)
        => new(stateHash, potionMask, potionStrategicCost, allowPaid, mode, beamWidth,
            enhancedRetention, disableTurnBoundaryRollouts, relaxZeroPotion, minPaidPotionTurn,
            nodeQuota, turnHorizon);

    internal static bool HasCleanZeroLossPortfolioWin(
        bool hasVictory,
        in HotRouteKey bestKey,
        in HotSearchPolicy hotPolicy)
        => !hotPolicy.HasNonPotionNonDeathSaveHeal
            && !hotPolicy.HasForcedOrZeroCostHealOrUnknownPotion
            && !hotPolicy.HasRootCombatGeneratedPotion
            && !(hotPolicy.BeltFullAtRoot && hotPolicy.BaseReplacementCreditCenti > 0 && bestKey.EmptyPotionSlots == 0)
            && HasCleanZeroLossPortfolioWin(
                hasVictory,
                in bestKey,
                cleanTheftRecovery: IsCleanTheftRecovery(in bestKey, in hotPolicy),
                satisfiesHardConstraints: HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy),
                hasGrowthOrAlchemize: hotPolicy.HasPureGrowthTargets || hotPolicy.HasPotentialGrowthUpside || (hotPolicy.HasAlchemizeInDeck && !hotPolicy.HasSozu),
                battleHpLostSoFar: hotPolicy.BattleHpLostSoFar,
                initialPlayerMaxHp: hotPolicy.InitialPlayerMaxHp,
                bossHpRelief: hotPolicy.StrategicBossHpRelief,
                postCombatRelicHeal: hotPolicy.PostCombatRelicHeal);

    internal static bool HasCleanZeroLossPortfolioWin(
        bool hasVictory,
        in HotRouteKey bestKey,
        bool cleanTheftRecovery,
        bool satisfiesHardConstraints,
        bool hasGrowthOrAlchemize,
        int battleHpLostSoFar,
        int initialPlayerMaxHp,
        BossHpRelief bossHpRelief,
        PostCombatRelicHealProfile postCombatRelicHeal)
    {
        if (!hasVictory
            || !bestKey.Survives
            || bestKey.DeathSaveUseCount != 0
            || !cleanTheftRecovery
            || bestKey.OptionalPaidPotionCount != 0
            || !satisfiesHardConstraints
            || !bestKey.AllStrategyTargetsSatisfied
            || bestKey.EnemyHp > 0
            || hasGrowthOrAlchemize
            || bestKey.GrowthRewardCount > 0)
        {
            return false;
        }

        bool noPersistentLoss = bestKey.HasCentiPrecision
            ? bestKey.NetPersistentHpDeltaCenti >= 0
            : bestKey.StrategicHpDeficit <= 0;
        if (!noPersistentLoss)
            return false;

        int endMaxHp = bestKey.EndPlayerMaxHp > 0 ? bestKey.EndPlayerMaxHp : initialPlayerMaxHp;
        if (bossHpRelief != BossHpRelief.RunEnding && endMaxHp < initialPlayerMaxHp)
            return false;

        if (bestKey.ProjectedBattleHpLost <= battleHpLostSoFar)
            return true;

        if (endMaxHp <= 0)
            return false;
        int postCombatHeal = HotRouteQuality.RankedPostCombatRelicHeal(
            postCombatRelicHeal,
            completeVictory: true,
            bestKey.PlayerHp,
            endMaxHp);
        return bestKey.PlayerHp + postCombatHeal >= endMaxHp;
    }

    private static bool HasPriorPaidUse(ReadOnlySpan<string> potionIds, HotRules rules)
    {
        foreach (string entry in potionIds)
        {
            HotCustomPotionId id = HotPotionCatalog.FindByEntry(entry);
            if (!PotionValuationRegistry.HasZeroCarryValue(id, rules.Potions[rules.GetPotionDefId(id)].Rarity))
                return true;
        }
        return false;
    }

    internal static SolverSearchProfile? WidenAfter(
        SolverSearchProfile profile,
        in HotPassOutcome pass,
        int widthCeiling,
        bool victoryHasUpside,
        int memberNodeCeiling = MemberNodeCeiling,
        bool allowHorizonWiden = false,
        bool deterministicMode = false)
    {
        if (pass.Stats.HardCapacityLimitReached)
            return null;

        if (!deterministicMode)
        {
            bool hitNodeLimit = pass.Stats.HitParentLimit || pass.Stats.HitTurnNodeLimit;
            int nodes = hitNodeLimit ? Math.Min(MemberNodeCeiling, profile.MaxExpandedNodes * 2) : profile.MaxExpandedNodes;
            int piles = pass.Stats.HitPileChoiceLimit ? Math.Min(64, profile.MaxPileChoiceBranchesPerAction + 8) : profile.MaxPileChoiceBranchesPerAction;
            int hand = pass.Stats.HitHandChoiceLimit ? Math.Min(64, profile.MaxHandChoiceBranchesPerAction + 8) : profile.MaxHandChoiceBranchesPerAction;
            if (nodes != profile.MaxExpandedNodes || piles != profile.MaxPileChoiceBranchesPerAction
                || hand != profile.MaxHandChoiceBranchesPerAction)
            {
                return profile with
                {
                    MaxExpandedNodes = nodes,
                    MaxPileChoiceBranchesPerAction = piles,
                    MaxHandChoiceBranchesPerAction = hand,
                };
            }

            bool canWidenBeam = pass.StopReason == SearchStopReason.PrunedFrontierExhausted
                || (pass.StopReason == SearchStopReason.PostVictoryTurnLimit && victoryHasUpside);
            if (!hitNodeLimit && pass.Stats.HitBeamLimit && canWidenBeam)
            {
                int nextRung = profile.BeamWidth < 960 ? 960 : profile.BeamWidth + 320;
                if (nextRung <= widthCeiling)
                    return WidenBeam(profile, nextRung);
            }

            return null;
        }

        // det_node_v1 widening: unified node ceiling (no 2M WidenBeam clamp), no mixed-cap
        // stranding when HitTurnNodeLimit coincides with a horizon stop, and strict monotone
        // advancement across bounded dimensions to guarantee finite termination.
        int effectiveNodeCeiling = Math.Max(profile.MaxExpandedNodes, Math.Max(1, memberNodeCeiling));
        bool detHitNodeLimit = pass.Stats.HitParentLimit || pass.Stats.HitTurnNodeLimit;
        int detNodes = detHitNodeLimit
            ? Math.Max(profile.MaxExpandedNodes, (int)Math.Min((long)effectiveNodeCeiling, (long)profile.MaxExpandedNodes * 2L))
            : profile.MaxExpandedNodes;
        int detPiles = pass.Stats.HitPileChoiceLimit
            ? Math.Max(profile.MaxPileChoiceBranchesPerAction, Math.Min(64, profile.MaxPileChoiceBranchesPerAction + 8))
            : profile.MaxPileChoiceBranchesPerAction;
        int detHand = pass.Stats.HitHandChoiceLimit
            ? Math.Max(profile.MaxHandChoiceBranchesPerAction, Math.Min(64, profile.MaxHandChoiceBranchesPerAction + 8))
            : profile.MaxHandChoiceBranchesPerAction;
        if (detNodes > profile.MaxExpandedNodes
            || detPiles > profile.MaxPileChoiceBranchesPerAction
            || detHand > profile.MaxHandChoiceBranchesPerAction)
        {
            return profile with
            {
                MaxExpandedNodes = detNodes,
                MaxPileChoiceBranchesPerAction = detPiles,
                MaxHandChoiceBranchesPerAction = detHand,
            };
        }

        bool isHorizonStop = pass.StopReason is SearchStopReason.TurnLimit
            or SearchStopReason.BossStagnation
            or SearchStopReason.ProgressStall;
        bool canWidenOnHorizon = allowHorizonWiden && isHorizonStop;
        bool detCanWidenBeam = pass.StopReason == SearchStopReason.PrunedFrontierExhausted
            || (pass.StopReason == SearchStopReason.PostVictoryTurnLimit && victoryHasUpside)
            || canWidenOnHorizon;
        bool blockedByNodeCap = (pass.Stats.HitParentLimit && !(canWidenOnHorizon && pass.Stats.HitTurnNodeLimit))
            || (pass.Stats.HitTurnNodeLimit && !canWidenOnHorizon);
        bool needsBeamWiden = pass.Stats.HitBeamLimit
            || (canWidenOnHorizon && pass.Stats.HitTurnNodeLimit);
        if (!blockedByNodeCap && needsBeamWiden && detCanWidenBeam)
        {
            int nextRung = profile.BeamWidth < 960 ? 960 : profile.BeamWidth + 320;
            if (nextRung > profile.BeamWidth && nextRung <= widthCeiling)
            {
                SolverSearchProfile widened = WidenBeam(profile, nextRung, effectiveNodeCeiling, deterministicMode: true);
                if (IsStrictProfileAdvance(profile, widened))
                    return widened;
            }
        }

        return null;
    }

    internal static bool IsStrictProfileAdvance(SolverSearchProfile previous, SolverSearchProfile next)
        => next.BeamWidth >= previous.BeamWidth
            && next.MaxExpandedNodes >= previous.MaxExpandedNodes
            && next.MaxPileChoiceBranchesPerAction >= previous.MaxPileChoiceBranchesPerAction
            && next.MaxHandChoiceBranchesPerAction >= previous.MaxHandChoiceBranchesPerAction
            && (next.BeamWidth > previous.BeamWidth
                || next.MaxExpandedNodes > previous.MaxExpandedNodes
                || next.MaxPileChoiceBranchesPerAction > previous.MaxPileChoiceBranchesPerAction
                || next.MaxHandChoiceBranchesPerAction > previous.MaxHandChoiceBranchesPerAction);

    private const int MemberNodeCeiling = 2_000_000;

    internal static SolverSearchProfile WidenBeam(
        SolverSearchProfile profile,
        int width,
        int nodeCeiling = MemberNodeCeiling,
        bool deterministicMode = false)
    {
        if (!deterministicMode)
        {
            return profile with
            {
                BeamWidth = width,
                MaxExpandedNodes = (int)Math.Min(MemberNodeCeiling,
                    ((long)profile.MaxExpandedNodes * width + profile.BeamWidth - 1) / profile.BeamWidth),
            };
        }

        int effectiveCeiling = Math.Max(profile.MaxExpandedNodes, Math.Max(1, nodeCeiling));
        long scaled = ((long)profile.MaxExpandedNodes * width + profile.BeamWidth - 1) / profile.BeamWidth;
        return profile with
        {
            BeamWidth = Math.Max(profile.BeamWidth, width),
            MaxExpandedNodes = (int)Math.Min(effectiveCeiling, Math.Max(profile.MaxExpandedNodes, scaled)),
        };
    }

    private const int Stage3bRescueWidth = 160;
    private const int Stage3bRescueNodes = 650_000;

    /// <summary>
    /// Captures the canonical comparison quality of an already-materialized <see cref="SolverResult"/>
    /// against <paramref name="root"/> and <paramref name="policy"/>.
    /// </summary>
    public static SolverInterimResult CaptureQuality(
        CombatRootSnapshot root,
        SearchPolicySnapshot policy,
        SolverResult result)
    {
        if (result.ComparisonQuality is { } existing)
            return existing;

        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootPotionCosts = HotPotionPolicy.BuildRootSlotCosts(
            root, in rootState, rootBundle.Rules, policy.PotionStrategy.Thresholds);
        BattleDamageSnapshot battleDamage = new(
            HpLostSoFar: result.BattleHpLostSoFar,
            SoldHpCommitted: result.SoldHp,
            PotionsUsedSoFar: result.BattlePotionsUsedSoFar,
            PotionIdsUsedSoFar: result.BattlePotionIdsUsedSoFar,
            HpRecoveredOrGainedSoFar: result.BattleHpRecoveredOrGainedSoFar);
        HotSearchPolicy hotPolicy = new(root, battleDamage, policy, rootBundle.Rules, in rootState, rootPotionCosts);
        HotRouteKey key = HotRouteQuality.FromSolverResult(result, in hotPolicy);
        return HotRouteQuality.ToInterimResult(in key, in hotPolicy);
    }

    public static SolverResult SolveSingleBeam(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        CancellationToken cancellationToken)
    {
        Stopwatch requestClock = Stopwatch.StartNew();
        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootPotionCosts = HotPotionPolicy.BuildRootSlotCosts(
            root, in rootState, rootBundle.Rules, policy.PotionStrategy.Thresholds);
        HotSearchPolicy hotPolicy = new(root, battleDamage, policy, rootBundle.Rules, in rootState, rootPotionCosts);
        HotEvalLookup evalLookup = new(rootBundle.Rules);

        long softBudgetMs = Math.Max(1L, policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds);
        int maxNodes = Math.Max(1, policy.Profile.MaxExpandedNodes);
        bool detMode = policy.DeterministicNodeBudgetEnabled;
        long detWatchdogMs = detMode && policy.DeterministicSafetyWatchdogMilliseconds is int sWd && sWd > 0 ? sWd : 0L;
        HotSearchBudget budget = new(
            requestClock,
            softBudgetMs,
            cancellationToken,
            deterministicNodeMode: detMode,
            safetyWatchdogMilliseconds: detWatchdogMs,
            deterministicBaseTotalNodes: detMode ? policy.DeterministicBaseTotalNodes : 0L,
            captureBoundaryTrace: detMode && policy.CaptureDeterministicBoundaryTrace);
        int dop = ResolveEffectiveDop(policy);

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(hotPolicy.TranspositionEntryLimit);
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(dop) { MeasurePhasePerformance = policy.MeasurePhasePerformance };
        using HotRolloutEvaluator? rolloutEvaluator = policy.EnableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(dop, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);

        try
        {
            bool isDisabledMode = hotPolicy.EffectivePotionPolicy == SolverPotionPolicy.Disabled;
            bool allowPaidOptional = !isDisabledMode;
            bool allowZeroCostOptional = !isDisabledMode;
            bool allowForced = hotPolicy.HasForcedDirectives;

            int beamWidth = ResolveInitialBeamWidth(policy.Profile.BeamWidth, in hotPolicy);
            if (allowForced)
                beamWidth = ResolveStagePotionBeamWidth(beamWidth);
            bool disableTt = (policy.TranspositionPruningDisabledMask & 1) != 0;

            HotIncumbentBound incumbent = HotIncumbentBound.None;
            HotTrackUpperBound singleZeroCeiling = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in hotPolicy);
            HotTrackUpperBound singlePaidCeiling = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in hotPolicy);

            HotPassOutcome pass = RunBeamPass(
                rootBundle,
                in hotPolicy,
                in evalLookup,
                rootPotionCosts,
                policy.Profile,
                budget,
                nodeArena,
                ref mainStateArena,
                ref compactStateArena,
                tt,
                retention,
                expander,
                rolloutEvaluator,
                beamWidth,
                maxNodesForPass: maxNodes,
                allowPaidOptionalPotions: allowPaidOptional,
                allowZeroCostOptionalPotions: allowZeroCostOptional,
                allowForcedPotions: allowForced,
                maxPotionUses: -1,
                disableTt: disableTt,
                evalMode: HotEvalMode.Balanced,
                preferPotionBuckets: allowPaidOptional && (hotPolicy.PaidOptionalPotionCount > 0 || (hotPolicy.HasForcedEntropicBrew && !hotPolicy.HasSozu)),
                ref incumbent,
                progressCallback: null,
                phaseLabel: "正在搜索路线",
                reviewedOffset: 0,
                enableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts,
                rolloutHorizonTurns: Stage1RolloutHorizon,
                externalZeroPaidUpperBound: singleZeroCeiling,
                externalPaidUpperBound: singlePaidCeiling);

            HotRolloutStats passRolloutStats = pass.RolloutStats;
            EmitRolloutDiagnostics(in passRolloutStats, policy);

            HotRouteKey passBestKey = pass.BestKey;
            ValidateHardPotionConstraints(
                in passBestKey,
                pass.HasBest,
                in hotPolicy,
                policy.PotionStrategy,
                allowPrePlayVictoryBypass: pass.HardPotionConstraintBypassedByPrePlayVictory);

            int potionHpRequired = passBestKey.OptionalPotionStrategicCost;
            HotMaterializeMetrics metrics = new(
                ExpandedNodes: pass.Stats.ExpandedParents,
                TotalExpandedNodes: pass.Stats.ExpandedParents,
                TransitionCount: pass.Stats.Transitions,
                TotalTransitionCount: pass.Stats.Transitions,
                ChoiceBranchesEvaluated: pass.Stats.ChoiceBranches,
                TotalChoiceBranchesEvaluated: pass.Stats.ChoiceBranches,
                DuplicateCardBranchesPruned: pass.Stats.DuplicateCardsPruned,
                TranspositionBranchesPruned: pass.Stats.TranspositionPrunes,
                PrimaryIncumbentBranchesPruned: pass.Stats.IncumbentPrunes,
                PrimaryIncumbentUpdates: pass.PrimaryIncumbentUpdates,
                StandPatProbes: pass.Stats.StandPatProbes,
                EndTurnPrefixCaptures: pass.Stats.EndTurnPrefixCaptures,
                EndTurnPrefixReuses: pass.Stats.EndTurnPrefixReuses,
                ParallelExpansionWaves: pass.Stats.ParallelWaves,
                ParallelExpansionWorkItems: pass.Stats.ParallelWorkItems,
                MaxParallelExpansionConcurrency: pass.Stats.MaxConcurrency,
                TranspositionCount: pass.PeakTranspositionCount,
                TranspositionLimitBypasses: tt.LimitBypasses,
                StandPatCacheCount: pass.PeakStandPatCacheCount,
                SearchedTurns: pass.SearchedTurns,
                BoundaryReason: ResolveEffectiveBoundaryReason(in pass),
                OnlyDeathRoutesFound: pass.OnlyDeathRoutes,
                WorkerAllocatedBytes: pass.Stats.WorkerAllocatedBytes,
                TotalWorkerAllocatedBytes: pass.Stats.WorkerAllocatedBytes,
                Gen0Collections: pass.Gen0,
                Gen1Collections: pass.Gen1,
                Gen2Collections: pass.Gen2,
                GcPauseDuration: pass.GcPause,
                Elapsed: pass.Elapsed,
                TotalSearchElapsed: requestClock.Elapsed,
                PotionHpSaved: 0,
                PotionHpRequired: potionHpRequired,
                PotionBranchesRejected: 0,
                WasLosslesslyExhausted: pass.WasLosslesslyExhausted,
                StopReason: pass.StopReason);

            SolverResult result = HotPlanMaterializer.Materialize(
                root,
                displayNames,
                battleDamage,
                policy,
                rootBundle,
                in hotPolicy,
                rootPotionCosts,
                nodeArena,
                pass.BestNodeId,
                in passBestKey,
                in metrics);
            result.SingleSessionSearch = true;
            result.IsPreliminary = false;
            result.EscalationStage = 1;
            result.IsDefeatProven = pass.WasLosslesslyExhausted && pass.OnlyDeathRoutes;
            result.ActionLimitTruncations = pass.Stats.ActionLimitTruncations;
            result.CompletedPassCount = 1;
            if (detMode)
            {
                bool singleWatchdogHit = budget.IsTimeExpired || budget.IsSafetyWatchdogTriggered;
                result.CompletedFullPassCount = 1;
                result.TotalCommittedParents = pass.Stats.CommittedParents;
                result.TotalCommittedChildren = pass.Stats.CommittedChildren;
                result.SafetyWatchdogTriggered = singleWatchdogHit;
                if (singleWatchdogHit)
                {
                    result.StopReason = SearchStopReason.TimeLimit;
                    result.DeterministicStopKind = nameof(DeterministicStopKind.SafetyWatchdog);
                }
                else if (budget.DetStopKind != DeterministicStopKind.None)
                {
                    result.DeterministicStopKind = budget.DetStopKind.ToString();
                }
                result.PeakNodeArenaCount = pass.PeakNodeArenaCount;
                result.PeakChoiceArenaCount = pass.PeakChoiceArenaCount;
                result.PeakPackedStateBytes = pass.Stats.PeakPackedStateBytes;
                result.PeakCompactionCombinedPackedBytes = pass.Stats.PeakCompactionCombinedPackedBytes;
                result.PeakTranspositionCount = pass.PeakTranspositionCount;
                result.DeterministicBoundaryTrace = budget.SnapshotBoundaryTrace();
            }
            return result;
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    public static SolverResult Solve(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        CancellationToken cancellationToken,
        Action<SolverProgress>? progressCallback = null,
        Action<SolverResult>? onPreliminaryResult = null)
    {
        Stopwatch requestClock = Stopwatch.StartNew();

        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootPotionCosts = HotPotionPolicy.BuildRootSlotCosts(
            root, in rootState, rootBundle.Rules, policy.PotionStrategy.Thresholds);
        HotSearchPolicy hotPolicy = new(root, battleDamage, policy, rootBundle.Rules, in rootState, rootPotionCosts);
        HotEvalLookup evalLookup = new(rootBundle.Rules);

        long liveSolveCeilingMs = (long)Math.Round(
            Math.Clamp(
                policy.MaxCombatSolveSeconds > 0d
                    ? policy.MaxCombatSolveSeconds
                    : SearchPolicySnapshot.DefaultMaxCombatSolveSeconds,
                SearchPolicySnapshot.MinMaxCombatSolveSeconds,
                SearchPolicySnapshot.MaxMaxCombatSolveSeconds) * 1000d);

        long softBudgetMs = policy.BudgetOverrideMilliseconds is { } overrideMs
            ? Math.Max(1L, overrideMs)
            : (!policy.FixedBudget && policy.AdaptiveEscalationEnabled
                ? liveSolveCeilingMs
                : Math.Max(1L, policy.Profile.SoftTimeBudgetMilliseconds));

        bool isDefaultAdaptiveProfile = policy.AdaptiveEscalationEnabled
            && policy.Profile.BeamWidth == SolverSearchProfile.Default.BeamWidth
            && policy.Profile.MaxExpandedNodes == SolverSearchProfile.Default.MaxExpandedNodes;

        int configuredBeam = ResolveInitialBeamWidth(policy.Profile.BeamWidth, in hotPolicy);
        int configuredNodes = Math.Max(1, policy.Profile.MaxExpandedNodes);
        bool canScaleCustomAdaptive = policy.AdaptiveEscalationEnabled
            && !isDefaultAdaptiveProfile
            && configuredNodes >= 30_000;
        bool canScaleAdaptiveStages = isDefaultAdaptiveProfile || canScaleCustomAdaptive;

        int stage1Width = isDefaultAdaptiveProfile ? Stage1AdaptiveWidth : configuredBeam;
        int stage1NodeCeiling = isDefaultAdaptiveProfile
            ? Stage1AdaptiveNodes
            : (canScaleCustomAdaptive
                ? Math.Max(HotSearchConstants.MinimumTurnLayerExpandedNodes, (int)(((long)configuredNodes * 35L) / 100L))
                : configuredNodes);
        int stage2Width = isDefaultAdaptiveProfile ? Stage2AdaptiveWidth : ResolveWidenedBeamWidth(configuredBeam);
        int stage2NodeCeiling = isDefaultAdaptiveProfile
            ? Stage2AdaptiveNodes
            : (canScaleCustomAdaptive
                ? Math.Min(configuredNodes, Math.Max(stage1NodeCeiling + HotSearchConstants.MinimumTurnLayerExpandedNodes, (int)(((long)configuredNodes * 68L) / 100L)))
                : configuredNodes);
        int stage3Width = isDefaultAdaptiveProfile
            ? Stage3AdaptiveWidth
            : Math.Min(HotSearchConstants.MaxBeamWidth, Math.Max(stage2Width, (stage2Width * 4) / 3));
        int stage3bWidth = isDefaultAdaptiveProfile
            ? Stage3bRescueWidth
            : Math.Min(HotSearchConstants.MaxBeamWidth, Math.Max(stage3Width, (stage3Width * 6) / 5));
        int stage3NodeCeiling = isDefaultAdaptiveProfile ? Stage3AdaptiveNodes : configuredNodes;
        int maxTotalNodes = isDefaultAdaptiveProfile
            ? Math.Max(stage3NodeCeiling, Stage3bRescueNodes)
            : configuredNodes;

        bool detMode = policy.DeterministicNodeBudgetEnabled;
        long detWatchdogMs = detMode && policy.DeterministicSafetyWatchdogMilliseconds is int wdMs && wdMs > 0
            ? wdMs
            : 0L;
        long maxExtendedBudgetMs = (!detMode
            && !policy.FixedBudget
            && !policy.BudgetOverrideMilliseconds.HasValue
            && double.IsFinite(policy.UnwonExtendMaxSeconds)
            && policy.UnwonExtendMaxSeconds > 0d)
            ? Math.Max(softBudgetMs, (long)Math.Round(
                Math.Clamp(policy.UnwonExtendMaxSeconds, 0d, SearchPolicySnapshot.MaxMaxCombatSolveSeconds) * 1000d))
            : softBudgetMs;

        bool allowStagnation = !detMode
            && !policy.FixedBudget
            && !policy.BudgetOverrideMilliseconds.HasValue
            && double.IsFinite(policy.WinStagnationStopSeconds)
            && policy.WinStagnationStopSeconds > 0d;
        long winStagnationMs = allowStagnation
            ? (long)Math.Round(Math.Clamp(policy.WinStagnationStopSeconds, 0d, 300d) * 1000d)
            : 0L;
        long paidPotionStagnationMs = allowStagnation
            ? Math.Max(
                winStagnationMs,
                double.IsFinite(policy.PaidPotionStagnationStopSeconds) && policy.PaidPotionStagnationStopSeconds > 0d
                    ? (long)Math.Round(Math.Clamp(policy.PaidPotionStagnationStopSeconds, 0d, 900d) * 1000d)
                    : winStagnationMs)
            : 0L;
        long winStagnationMinMs = allowStagnation
            && double.IsFinite(policy.WinStagnationMinSeconds)
            && policy.WinStagnationMinSeconds > 0d
            ? (long)Math.Round(Math.Clamp(policy.WinStagnationMinSeconds, 0d, 300d) * 1000d)
            : 0L;

        HotSearchBudget fullBudget = new(
            requestClock,
            softBudgetMs,
            cancellationToken,
            policy.Interaction,
            maxExtendedBudgetMilliseconds: maxExtendedBudgetMs,
            winStagnationMilliseconds: winStagnationMs,
            paidPotionStagnationMilliseconds: paidPotionStagnationMs,
            winStagnationMinMilliseconds: winStagnationMinMs,
            deterministicNodeMode: detMode,
            safetyWatchdogMilliseconds: detWatchdogMs,
            deterministicStagnationEnabled: detMode && policy.EnableDetNodeStagnation,
            deterministicWinStagnationPasses: policy.DeterministicWinStagnationPasses,
            deterministicPaidPotionStagnationPasses: policy.DeterministicPaidPotionStagnationPasses,
            deterministicWinStagnationNodes: policy.DeterministicWinStagnationNodes,
            deterministicPaidPotionStagnationNodes: policy.DeterministicPaidPotionStagnationNodes,
            deterministicMinNodesBeforeEarlyStop: policy.DeterministicMinNodesBeforeEarlyStop,
            deterministicBaseTotalNodes: policy.DeterministicBaseTotalNodes,
            deterministicUnwonExtendTotalNodes: policy.DeterministicUnwonExtendTotalNodes,
            captureBoundaryTrace: detMode && policy.CaptureDeterministicBoundaryTrace);
        HotSafeWinTracker? safeWinTracker = (winStagnationMs > 0L || fullBudget.IsDeterministicStagnationActive)
            ? new HotSafeWinTracker(in hotPolicy, fullBudget)
            : null;
        int dop = ResolveEffectiveDop(policy);
        bool disableTt = (policy.TranspositionPruningDisabledMask & 1) != 0;
        HotLivePreviewState? livePreview = progressCallback != null
            ? new HotLivePreviewState(
                root,
                displayNames,
                battleDamage,
                policy,
                rootBundle,
                in hotPolicy,
                rootPotionCosts,
                requestClock,
                fullBudget,
                dop,
                progressCallback)
            : null;

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(hotPolicy.TranspositionEntryLimit);
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(dop) { MeasurePhasePerformance = policy.MeasurePhasePerformance };
        using HotRolloutEvaluator? rolloutEvaluator = policy.EnableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(dop, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);

        try
        {
            bool smart = hotPolicy.EffectivePotionPolicy == SolverPotionPolicy.Smart;
            bool optional = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
            bool forced = hotPolicy.HasForcedDirectives;
            bool paidPotions = smart && (hotPolicy.PaidOptionalPotionCount > 0
                || hotPolicy.ZeroCostOptionalPotionCount > 0 || hotPolicy.CanGenerateRockAtTurnSetup
                || ((hotPolicy.HasAlchemizeInDeck || hotPolicy.HasForcedEntropicBrew) && !hotPolicy.HasSozu));
            bool sharedZeroPrefix = !hotPolicy.HasHardPotionConstraint && (smart || !optional);
            bool eliteOrBoss = hotPolicy.IsEliteEncounter || hotPolicy.IsBossEncounter;
            bool rootHasWaterfallGiant = false;
            if (hotPolicy.WaterfallGiantDefId != 0)
            {
                for (int r = 0; r < rootState.RosterCount; r++)
                {
                    if (rootState.Enemies[rootState.ActiveEnemyRoster[r]].MonsterDefId == hotPolicy.WaterfallGiantDefId)
                    {
                        rootHasWaterfallGiant = true;
                        break;
                    }
                }
            }
            bool portfolioEnabled = canScaleAdaptiveStages && policy.EnableAnytimePortfolio;
            int portfolioWidthCeiling = detMode
                ? (policy.DeterministicWidthCeilingOverride > 0
                    ? Math.Max(HotSearchConstants.MaxBeamWidth, policy.DeterministicWidthCeilingOverride)
                    : 1_920)
                : PortfolioWidthCeiling(maxExtendedBudgetMs);

            long totalExpanded = 0, totalCommittedParents = 0, totalCommittedChildren = 0;
            long totalTransitions = 0, totalChoices = 0, totalAllocated = 0;
            long totalTtPrunes = 0, totalDupPrunes = 0, totalIncumbentPrunes = 0;
            long peakPackedStateBytes = 0, peakCompactionCombinedPackedBytes = 0;
            int peakNodeArenaCount = 0, peakChoiceArenaCount = 0, peakTranspositionCount = 0;
            long totalStageWall = 0, totalCommitWall = 0, totalPruneMidWall = 0, totalPruneTurnWall = 0, totalCompactWall = 0, totalStandPatWall = 0;
            long totalChoiceTreeCpu = 0, totalChoiceProbeCpu = 0, totalPackHashCpu = 0, totalEvalCpu = 0, totalNonChoiceStepCpu = 0;
            int totalGen0 = 0, totalGen1 = 0, totalGen2 = 0;
            TimeSpan totalGcPause = TimeSpan.Zero;
            HotRolloutStats totalRolloutStats = default;
            int passCount = 0, fullPassCount = 0, actionLimitTruncations = 0;
            HotPassOutcome bestPass = default;
            HotRouteKey bestKey = default, baselineKey = default;
            bool hasBaselineKey = false;
            SolverResult? materializedBest = null;
            HotStepTrace bestTrace = default;
            HotEvalMode bestTraceMode = HotEvalMode.Balanced;
            ulong bestFirstTurnSig = 0;
            ulong bestTwoTurnSig = 0;
            byte bestFirstTurnPotions = 0;
            HotStepTrace secondaryTrace = default;
            HotRouteKey secondaryKey = default;
            byte secondaryFirstTurnPotions = byte.MaxValue;
            bool hasSecondaryTrace = false;
            HotStepTrace altWinTrace = default;
            HotRouteKey altWinKey = default;
            bool hasAltWinTrace = false;
            HotStepTrace extraTurnT1Trace = default;
            bool hasExtraTurnT1Trace = false;
            HotStepTrace tabuWinTrace = default;
            bool hasTabuWinTrace = false;
            bool tabuWinAllowPaidSuffix = true;
            HotStepTrace delayedWinTrace = default;
            bool hasDelayedWinTrace = false;
            int delayedWinMinPotTurn = 0;
            int potionHpSaved = 0, potionBranchesRejected = 0;
            int stage = 1;
            bool previewPublished = false;
            bool prefixTruncated = false;
            bool prefixPruned = false;
            bool practical = false, certified = false, defeatProven = false;
            bool zeroPotProvenDead = false, zeroPotLosslesslyExhausted = false, zeroPaidProvenDead = false;
            bool hasZeroCostOptionalPotions = HasZeroCostOptionalPotions(in hotPolicy);
            bool searchedFreePotionPass = !sharedZeroPrefix;
            SearchStopReason lastStop = SearchStopReason.None;
            int retiredPortfolioModes = 0;

            HotTrackUpperBound staticZeroPaidCeiling = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in hotPolicy);
            HotTrackUpperBound staticPaidCeiling = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in hotPolicy);
            HotTrackUpperBound globalZeroPaidUpperBound = staticZeroPaidCeiling;
            HotTrackUpperBound globalPaidUpperBound = staticPaidCeiling;
            HotIncumbentBound globalIncumbent = HotIncumbentBound.None;

            bool CleanWin() => bestPass.HasVictory && bestKey.Survives && bestKey.DeathSaveUseCount == 0
                && IsCleanTheftRecovery(in bestKey, in hotPolicy);

            bool ReachedPlayerTarget() => bestPass.HasVictory && MeetsPlayerTarget(
                in bestKey, in hotPolicy, rootPotionCosts, in rootState, rootBundle.Rules);

            bool SmartNeedsPaid(in HotRouteKey key) => smart && HotPotionPolicy.ShouldRunSmartPotionPass(
                in key, in hotPolicy, rootPotionCosts, in rootState, rootBundle.Rules);

            bool IsZeroPaidTrackRetired() => CleanWin()
                && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in globalZeroPaidUpperBound, in bestKey, in hotPolicy, allowScoreTie: true);

            bool IsZeroPaidTrackStrictlyRetired() => CleanWin()
                && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in globalZeroPaidUpperBound, in bestKey, in hotPolicy, allowScoreTie: false);

            bool IsPaidTrackRetired() => CleanWin()
                && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in globalPaidUpperBound, in bestKey, in hotPolicy, allowScoreTie: true);

            bool IsPaidTrackStrictlyRetired() => CleanWin()
                && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in globalPaidUpperBound, in bestKey, in hotPolicy, allowScoreTie: false);

            bool IsEconomicallyOptimal() => IsZeroPaidTrackRetired() && IsPaidTrackRetired();

            bool IsStrictlyOptimalWithScore() => IsZeroPaidTrackStrictlyRetired() && IsPaidTrackStrictlyRetired();

            bool PracticalZeroLoss() => IsEconomicallyOptimal()
                || (CleanWin()
                    && bestKey.ProjectedBattleHpLost <= 0
                    && bestKey.EnemyHp <= 0
                    && bestKey.OptionalPaidPotionCount == 0
                    && bestKey.AllStrategyTargetsSatisfied
                    && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy)
                    && !hotPolicy.HasPotentialGrowthUpside
                    && !hotPolicy.HasNonPotionNonDeathSaveHeal
                    && !hotPolicy.HasForcedOrZeroCostHealOrUnknownPotion
                    && !hotPolicy.HasRootCombatGeneratedPotion
                    && !(hotPolicy.HasAlchemizeInDeck && !hotPolicy.HasSozu)
                    && !(hotPolicy.BeltFullAtRoot && hotPolicy.BaseReplacementCreditCenti > 0 && bestKey.EmptyPotionSlots == 0)
                    && !SmartNeedsPaid(in bestKey)
                    && !HotPotionPolicy.CanAnyPaidPotionImproveOn(in bestKey, in hotPolicy, rootPotionCosts, in rootState, rootBundle.Rules));

            void MergePassUpperBounds(in HotPassOutcome pass, bool allowZeroPaidMerge, bool allowPaidMerge)
            {
                if (allowZeroPaidMerge)
                {
                    HotTrackUpperBound passZero = pass.ProvableZeroPaidUpperBound;
                    globalZeroPaidUpperBound = globalZeroPaidUpperBound.TighterOf(in passZero);
                }
                if (allowPaidMerge)
                {
                    HotTrackUpperBound passPaid = pass.ProvablePaidUpperBound;
                    globalPaidUpperBound = globalPaidUpperBound.TighterOf(in passPaid);
                }
            }

            void MarkZeroPaidProvenDead()
            {
                zeroPaidProvenDead = true;
                if (!globalZeroPaidUpperBound.IsDead)
                {
                    globalZeroPaidUpperBound = HotTrackUpperBound.Dead;
                }
            }

            void CheckEconomicOptimalityCompletion(in HotPassOutcome pass)
            {
                if (!IsEconomicallyOptimal())
                    return;
                bool passCertifiedBest = bestPass.HasVictory
                    && bestPass.StopReason == SearchStopReason.CertifiedCompletion
                    && bestPass.BestNodeId == pass.BestNodeId
                    && pass.StopReason == SearchStopReason.CertifiedCompletion;
                if (IsStrictlyOptimalWithScore() || passCertifiedBest)
                {
                    certified = true;
                }
                else
                {
                    practical = true;
                }
            }

            int ResolveActiveMemberNodeCeiling()
            {
                if (!detMode || policy.DeterministicUnwonMemberNodeCeiling <= 0)
                    return MemberNodeCeiling;
                int configuredCeiling = policy.DeterministicUnwonMemberNodeCeiling;
                if (configuredCeiling < MemberNodeCeiling)
                    return configuredCeiling;
                return !CleanWin() ? configuredCeiling : MemberNodeCeiling;
            }

            void ObservePassMemoryPeaks(in HotPassOutcome pass)
            {
                if (pass.PeakNodeArenaCount > peakNodeArenaCount)
                    peakNodeArenaCount = pass.PeakNodeArenaCount;
                if (pass.PeakChoiceArenaCount > peakChoiceArenaCount)
                    peakChoiceArenaCount = pass.PeakChoiceArenaCount;
                if (pass.Stats.PeakPackedStateBytes > peakPackedStateBytes)
                    peakPackedStateBytes = pass.Stats.PeakPackedStateBytes;
                if (pass.Stats.PeakCompactionCombinedPackedBytes > peakCompactionCombinedPackedBytes)
                    peakCompactionCombinedPackedBytes = pass.Stats.PeakCompactionCombinedPackedBytes;
                if (pass.PeakTranspositionCount > peakTranspositionCount)
                    peakTranspositionCount = pass.PeakTranspositionCount;
            }

            bool hallwayEarlyStopTriggered = false;
            bool CheckHallwayEarlyStop()
            {
                if (hallwayEarlyStopTriggered)
                    return true;
                if (detMode)
                {
                    // Legacy wall-clock hallway early-stop is bypassed in det_node_v1.
                    if (policy.DeterministicHallwayEarlyStopMaxHpLoss is not int detMaxLoss || detMaxLoss < 0)
                        return false;
                    if (hotPolicy.IsBossEncounter || hotPolicy.IsEliteEncounter || fullPassCount < 1)
                        return false;
                    if (totalCommittedParents < Math.Max(0L, policy.DeterministicMinNodesBeforeEarlyStop))
                        return false;
                    if (!CleanWin() || !bestKey.Won || bestPass.OnlyDeathRoutes)
                        return false;
                    if (bestKey.DeathSaveUseCount != 0)
                        return false;
                    if (!HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy))
                        return false;
                    if (bestKey.OptionalPaidPotionCount != 0)
                        return false;
                    if (!bestKey.AllStrategyTargetsSatisfied)
                        return false;
                    if (bestKey.ProjectedBattleHpLost > detMaxLoss)
                        return false;
                    hallwayEarlyStopTriggered = true;
                    fullBudget.MarkDeterministicHallwayEarlyStop();
                    fullBudget.RecordBoundaryTrace(
                        $"H{passCount}:f={fullPassCount}:tot={totalCommittedParents}:hp={bestKey.ProjectedBattleHpLost}:max={detMaxLoss}:ev=HallwayEarlyStop");
                    return true;
                }
                if (policy.PostPassEarlyStopMaxHpLoss is not int maxLoss || maxLoss < 0)
                    return false;
                if (hotPolicy.IsBossEncounter || hotPolicy.IsEliteEncounter || passCount < 1)
                    return false;
                if (!CleanWin() || !bestKey.Won || bestPass.OnlyDeathRoutes)
                    return false;
                if (bestKey.DeathSaveUseCount != 0)
                    return false;
                if (!HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy))
                    return false;
                if (bestKey.OptionalPaidPotionCount != 0)
                    return false;
                if (!bestKey.AllStrategyTargetsSatisfied)
                    return false;
                if (bestKey.ProjectedBattleHpLost > maxLoss)
                    return false;
                long minMs = double.IsFinite(policy.PostPassEarlyStopMinSeconds) && policy.PostPassEarlyStopMinSeconds > 0d
                    ? (long)Math.Round(policy.PostPassEarlyStopMinSeconds * 1000.0d)
                    : 0L;
                if (requestClock.ElapsedMilliseconds < minMs)
                    return false;
                if (requestClock.ElapsedMilliseconds >= fullBudget.EffectiveSoftBudgetMilliseconds)
                    return false;
                hallwayEarlyStopTriggered = true;
                return true;
            }

            bool CanContinue() => !certified && !practical && !IsEconomicallyOptimal() && !ReachedPlayerTarget()
                && !CheckHallwayEarlyStop()
                && !fullBudget.IsDeterministicStopTriggered
                && !fullBudget.IsExtendedAndWon
                && !fullBudget.IsTimeExpired && !fullBudget.IsCanceled && !fullBudget.IsTakeoverRequested;

            void PublishFirstRoute(int nodeId, in HotRouteKey key, in HotWaveStats stats)
            {
                previewPublished = true;
                HotPassOutcome preview = default(HotPassOutcome) with
                {
                    BestNodeId = nodeId,
                    BestKey = key,
                    HasBest = true,
                    HasVictory = key.Won,
                    Stats = stats,
                    SearchedTurns = Math.Max(1, (int)key.RouteTurn - hotPolicy.StartTurnNumber + 1),
                    Elapsed = requestClock.Elapsed,
                };
                SolverResult result = MaterializePassResult(root, displayNames, battleDamage, policy, rootBundle,
                    in hotPolicy, rootPotionCosts, nodeArena, in preview, tt, totalExpanded + stats.ExpandedParents,
                    totalTransitions + stats.Transitions, totalChoices + stats.ChoiceBranches,
                    totalAllocated + stats.WorkerAllocatedBytes, requestClock.Elapsed, 0, 0);
                onPreliminaryResult!(result.CloneAsPreliminary(stage));
            }

            RouteFoundCallback? previewCallback = onPreliminaryResult != null ? PublishFirstRoute : null;

            void PreserveIncumbent()
            {
                if (materializedBest == null && bestPass.HasBest)
                {
                    materializedBest = MaterializePassResult(root, displayNames, battleDamage, policy, rootBundle,
                        in hotPolicy, rootPotionCosts, nodeArena, in bestPass, tt, totalExpanded, totalTransitions,
                        totalChoices, totalAllocated, requestClock.Elapsed, potionHpSaved, potionBranchesRejected);
                }
            }

            void ConsiderSecondaryTrace(in HotStepTrace candidateTrace, in HotRouteKey candidateKey, bool candidateWon, bool candidateHasCompletedTurn)
            {
                if (candidateTrace.IsEmpty || !candidateKey.Survives || (!candidateWon && !candidateHasCompletedTurn))
                    return;

                if (candidateWon)
                {
                    ulong candTwoTurnSig = HotSuffixLns.ComputeTwoTurnPrefixSignature(in candidateTrace, out _);
                    if (candTwoTurnSig != 0UL && candTwoTurnSig != bestTwoTurnSig
                        && (!hasAltWinTrace || HotRouteQuality.IsBetterAcrossMembers(in candidateKey, in altWinKey, in hotPolicy)))
                    {
                        altWinTrace = candidateTrace;
                        altWinKey = candidateKey;
                        hasAltWinTrace = true;
                    }
                }

                ulong candSig = HotSuffixLns.ComputeFirstTurnPrefixSignature(in candidateTrace, out byte candT1Potions);
                if (candSig == 0UL || candSig == bestFirstTurnSig)
                    return;

                bool preferCandidate;
                if (!hasSecondaryTrace)
                {
                    preferCandidate = true;
                }
                else if (bestFirstTurnPotions > 0 && candT1Potions != secondaryFirstTurnPotions)
                {
                    preferCandidate = candT1Potions < secondaryFirstTurnPotions;
                }
                else
                {
                    preferCandidate = HotRouteQuality.IsBetterAcrossMembers(in candidateKey, in secondaryKey, in hotPolicy);
                }

                if (preferCandidate)
                {
                    secondaryTrace = candidateTrace;
                    secondaryKey = candidateKey;
                    secondaryFirstTurnPotions = candT1Potions;
                    hasSecondaryTrace = true;
                }
            }

            short[]? defaultPotionCosts = null;

            HotPassOutcome RunMember(
                SolverSearchProfile profile, HotEvalMode mode, bool allowPaid, bool allowFree, bool allowForced,
                bool rescue, int rolloutHorizon, ref HotIncumbentBound bound, string phaseLabel,
                SearchPhaseKind phaseKind,
                int maxPotionUses = -1, int lockedEndTurn = 0, bool trackBaseline = false, bool paidPhase = false,
                bool enableStructuralDedup = false, bool enableEnhancedRetention = false,
                bool relaxRunEndingOngoingHp = false, byte choiceScreeningTier = 0,
                bool disableTurnBoundaryRollouts = false, bool forceRelaxZeroPotion = false,
                int maxOptionalPaidPotions = -1, int maxOptionalPotionStrategicCost = -1,
                int minPaidPotionTurn = 0, HotTurn1TabuFilter turn1Tabu = default,
                int phaseFocusTurn = 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (fullBudget.IsTakeoverRequested)
                    return default;
                PreserveIncumbent();
                if (passCount > 0)
                    ResetSearchStateForNextPass(nodeArena, mainStateArena, compactStateArena, tt, expander);

                bool isPotionTightening = maxOptionalPotionStrategicCost >= 0;
                retention.RelaxZeroPotionReserve = (paidPhase && !CleanWin()) || forceRelaxZeroPotion;
                retention.MinZeroPotionReservePercent = isPotionTightening
                    ? 45
                    : (retention.RelaxZeroPotionReserve ? 25 : 0);
                retention.EnableEnhancedSigAndBuckets = enableEnhancedRetention;
                HotSearchPolicy memberPolicy = hotPolicy;
                short[] memberCosts = rootPotionCosts;
                if (maxPotionUses == 0)
                {
                    memberCosts = defaultPotionCosts ??= HotPotionPolicy.BuildRootSlotCosts(root, in rootState, rootBundle.Rules);
                    SearchPolicySnapshot zeroPolicy = policy with
                    {
                        PotionStrategy = new PotionStrategySnapshot(SolverPotionPolicy.Disabled, [])
                        {
                            Thresholds = policy.PotionStrategy.Thresholds,
                        },
                    };
                    memberPolicy = new(root, battleDamage, zeroPolicy, rootBundle.Rules, in rootState, memberCosts);
                }

                // P0-1: Always derive global track coverage from the ORIGINAL root hotPolicy & inventory,
                // never from memberPolicy (which replaces PotionStrategy with Disabled when maxPotionUses == 0).
                bool memberIsRestricted = turn1Tabu.IsActive
                    || maxOptionalPaidPotions >= 0
                    || maxOptionalPotionStrategicCost >= 0
                    || minPaidPotionTurn > 0;
                bool memberCoversZeroPaid = DoesPassCoverGlobalZeroPaidTrack(
                    in hotPolicy, allowFree, allowForced, maxPotionUses, memberIsRestricted, hasCheckpointSeed: false);
                bool memberCoversPaid = DoesPassCoverGlobalPaidTrack(
                    in hotPolicy, allowPaid, allowFree, allowForced, maxPotionUses, memberIsRestricted, hasCheckpointSeed: false);
                if (allowFree && maxPotionUses < 0 && !memberIsRestricted)
                    searchedFreePotionPass = true;

                bool useTurnBoundaryRollouts = policy.EnableTurnBoundaryRollouts && !disableTurnBoundaryRollouts;
                if (detMode && passCount > 0 && profile.MaxExpandedNodes > 0)
                {
                    DeterministicStopKind prePassDecision = fullBudget.EvaluateDeterministicBoundary(
                        allowStagnation: false,
                        allowExtendedFirstWin: false,
                        out bool prePassExtended,
                        allowExtension: true);
                    if (prePassExtended)
                    {
                        fullBudget.RecordBoundaryTrace(
                            $"M{passCount + 1}:f={fullPassCount}:tot={totalCommittedParents}:won={(bestPass.HasVictory ? 1 : 0)}:ev=extend");
                    }
                    if (prePassDecision != DeterministicStopKind.None)
                        return default;
                }
                fullBudget.BeginDeterministicPass(isFullPass: true);
                HotPassOutcome pass = RunBeamPass(rootBundle, in memberPolicy, in evalLookup, memberCosts,
                    profile, fullBudget, nodeArena, ref mainStateArena, ref compactStateArena, tt, retention, expander,
                    rolloutEvaluator, profile.BeamWidth, profile.MaxExpandedNodes, allowPaid, allowFree, allowForced,
                    maxPotionUses, disableTt, mode,
                    allowPaid && (hotPolicy.PaidOptionalPotionCount > 0 || (hotPolicy.HasForcedEntropicBrew && !hotPolicy.HasSozu)),
                    ref bound,
                    progressCallback, phaseLabel, totalExpanded, useTurnBoundaryRollouts, rolloutHorizon,
                    rescue, lockedEndTurn, previewPublished ? null : previewCallback,
                    enableChoiceLookahead: mode != HotEvalMode.BaseScoreOnly,
                    enableStructuralDedup: enableStructuralDedup,
                    enableEnhancedRetention: enableEnhancedRetention,
                    relaxRunEndingOngoingHp: relaxRunEndingOngoingHp,
                    choiceScreeningTier: choiceScreeningTier,
                    maxOptionalPaidPotions: maxOptionalPaidPotions,
                    maxOptionalPotionStrategicCost: maxOptionalPotionStrategicCost,
                    minPaidPotionTurn: minPaidPotionTurn,
                    turn1Tabu: turn1Tabu,
                    livePreview: livePreview,
                    phaseKind: phaseKind,
                    phaseFocusTurn: phaseFocusTurn,
                    totalTransitionsOffset: totalTransitions,
                    totalChoicesOffset: totalChoices,
                    totalAllocatedOffset: totalAllocated,
                    externalZeroPaidUpperBound: globalZeroPaidUpperBound,
                    externalPaidUpperBound: globalPaidUpperBound,
                    allowExportZeroPaidUpperBound: memberCoversZeroPaid,
                    allowExportPaidUpperBound: memberCoversPaid,
                    passIndex: passCount + 1,
                    totalTtPrunesOffset: totalTtPrunes,
                    safeWinTracker: safeWinTracker,
                    reviewedCommittedOffset: totalCommittedParents);

                AccumulatePassTotals(pass, ref totalExpanded, ref totalTransitions, ref totalChoices, ref totalAllocated,
                    ref totalGen0, ref totalGen1, ref totalGen2, ref totalGcPause, ref passCount, ref totalRolloutStats);
                totalCommittedParents += pass.Stats.CommittedParents;
                totalCommittedChildren += pass.Stats.CommittedChildren;
                fullPassCount++;
                ObservePassMemoryPeaks(in pass);
                fullBudget.CompleteDeterministicFullPass(totalCommittedParents, fullPassCount);
                if (passCount >= 1)
                    fullBudget.ArmStagnationAfterPass();
                if (fullBudget.IsTakeoverRequested)
                    return pass;
                MergePassUpperBounds(in pass, allowZeroPaidMerge: memberCoversZeroPaid, allowPaidMerge: memberCoversPaid);
                totalTtPrunes += pass.Stats.TranspositionPrunes;
                totalDupPrunes += pass.Stats.DuplicateCardsPruned;
                totalIncumbentPrunes += pass.Stats.IncumbentPrunes;
                totalStageWall += pass.Stats.StageWallTicks;
                totalCommitWall += pass.Stats.CommitWallTicks;
                totalPruneMidWall += pass.Stats.PruneMidWallTicks;
                totalPruneTurnWall += pass.Stats.PruneTurnWallTicks;
                totalCompactWall += pass.Stats.CompactWallTicks;
                totalStandPatWall += pass.Stats.StandPatWallTicks;
                totalChoiceTreeCpu += pass.Stats.ChoiceTreeCpuTicks;
                totalChoiceProbeCpu += pass.Stats.ChoiceProbeCpuTicks;
                totalPackHashCpu += pass.Stats.PackHashCpuTicks;
                totalEvalCpu += pass.Stats.EvalCpuTicks;
                totalNonChoiceStepCpu += pass.Stats.NonChoiceStepCpuTicks;
                lastStop = pass.StopReason;
                actionLimitTruncations += pass.Stats.ActionLimitTruncations;
                if (stage <= 3)
                {
                    prefixPruned |= IsPrefixPruned(pass.Stats);
                    prefixTruncated |= pass.CapacityBounded || pass.RolloutStats.RolloutCapacityDrops > 0
                        || pass.BoundaryReason is SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit
                        || pass.StopReason is SearchStopReason.TimeLimit or SearchStopReason.NodeLimit or SearchStopReason.PerTurnNodeLimit
                        || pass.Stats.HitTurnNodeLimit;
                }

                HotRouteKey key = pass.BestKey;
                if (!hasExtraTurnT1Trace && pass.BestExtraTurnT1NodeId >= 0)
                {
                    HotStepTrace candExtra = HotStepTrace.ExtractFromArena(nodeArena, pass.BestExtraTurnT1NodeId, hotPolicy.StartTurnNumber);
                    if (!candExtra.IsEmpty)
                    {
                        extraTurnT1Trace = candExtra;
                        hasExtraTurnT1Trace = true;
                    }
                }
                if (trackBaseline && pass.HasVictory && key.Won && key.Survives && key.ExplicitPotionCount == 0
                    && HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy)
                    && (!hasBaselineKey || HotRouteQuality.IsBetterAcrossMembers(in key, in baselineKey, in hotPolicy)))
                {
                    baselineKey = key;
                    hasBaselineKey = true;
                    HotEvaluator.TryUpdateCertifiedIncumbent(ref globalIncumbent, in baselineKey, in hotPolicy);
                }

                if (pass.HasVictory && key.Won)
                {
                    HotEvaluator.TryUpdateCertifiedIncumbent(ref globalIncumbent, in key, in hotPolicy);
                    if (key.Survives && !pass.OnlyDeathRoutes
                        && (!detMode
                            || HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy)
                            || pass.HardPotionConstraintBypassedByPrePlayVictory))
                    {
                        fullBudget.NotifyVictory();
                        if (safeWinTracker != null)
                        {
                            if (pass.BestNodeId >= 0)
                                safeWinTracker.ObserveArenaNode(nodeArena, pass.BestNodeId);
                            else
                                safeWinTracker.ObserveKey(in key);
                        }
                    }
                }

                if (!bestPass.HasBest || IsBetterPassOutcome(in pass, in bestPass, in hotPolicy))
                {
                    HotStepTrace prevBestTrace = bestTrace;
                    HotRouteKey prevBestKey = bestKey;
                    bool prevBestWon = bestPass.HasVictory;
                    bool prevBestCompleted = bestPass.HasCompletedTurnOngoing;

                    bestPass = pass;
                    bestKey = key;
                    materializedBest = null;
                    bestTrace = pass.BestNodeId >= 0
                        ? HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, hotPolicy.StartTurnNumber)
                        : default;
                    bestTraceMode = mode;
                    bestFirstTurnSig = HotSuffixLns.ComputeFirstTurnPrefixSignature(in bestTrace, out bestFirstTurnPotions);
                    bestTwoTurnSig = HotSuffixLns.ComputeTwoTurnPrefixSignature(in bestTrace, out _);
                    if (!prevBestTrace.IsEmpty)
                        ConsiderSecondaryTrace(in prevBestTrace, in prevBestKey, prevBestWon, prevBestCompleted);
                    potionHpSaved = key.OptionalPaidPotionCount > 0
                        ? HotPotionPolicy.HpSavedWholeHp(in baselineKey, in key)
                        : 0;
                    if (livePreview != null && bestPass.HasBest && !bestPass.IsMidTurnFallback)
                    {
                        PreserveIncumbent();
                        HotRouteKey globalBestKey = pass.BestNodeId >= 0
                            ? HotRouteQuality.Capture(in nodeArena.GetRef(pass.BestNodeId), in hotPolicy)
                            : bestKey;
                        if (materializedBest != null
                            && livePreview.TryPromoteFromResult(
                                materializedBest,
                                in globalBestKey,
                                bestPass.HasVictory,
                                bestPass.HasCompletedTurnOngoing,
                                bestPass.CompletedOngoingTurn))
                        {
                            livePreview.PublishProgress(
                                currentTurn: Math.Max(hotPolicy.StartTurnNumber, (int)bestKey.RouteTurn),
                                completedTurnLayers: Math.Max(0, bestPass.SearchedTurns),
                                playDepth: 0,
                                expandedNodes: pass.Stats.ExpandedParents,
                                reviewedWorldlines: totalExpanded,
                                maxNodes: profile.MaxExpandedNodes,
                                frontierNodes: 0,
                                endedNodes: 0,
                                phaseLabel: phaseLabel,
                                phaseKind: phaseKind,
                                phaseFocusTurn: phaseFocusTurn,
                                requestBudgetMs: (int)Math.Min(int.MaxValue, fullBudget.SoftTimeBudgetMilliseconds),
                                fallbackInterim: null,
                                force: true,
                                passIndex: passCount,
                                transpositionPrunes: totalTtPrunes,
                                activeTranspositionEntries: tt.ActiveEntryCount);
                        }
                    }
                }
                else
                {
                    if (pass.HasBest && pass.BestNodeId >= 0 && key.Survives && (pass.HasVictory || pass.HasCompletedTurnOngoing))
                    {
                        HotStepTrace candTrace = HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, hotPolicy.StartTurnNumber);
                        ConsiderSecondaryTrace(in candTrace, in key, pass.HasVictory, pass.HasCompletedTurnOngoing);
                    }
                    if (allowPaid && key.OptionalPaidPotionCount > 0)
                        potionBranchesRejected++;
                }

                if (policy.MeasurePhasePerformance || policy.DetailedDiagnostics || pass.Stats.HardCapacityLimitReached)
                {
                    using Process process = Process.GetCurrentProcess();
                    long incumbentV = (long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti;
                    long memberV = pass.HasBest
                        ? (long)key.NetPersistentHpDeltaCenti - key.NetPotionOpportunityCostCenti
                        : long.MinValue;
                    policy.Diagnostics.Info(
                        $"[HotSearchMember] stage={stage} mode={mode} width={profile.BeamWidth} earlyWidth={EarlyWidths(profile.BeamWidth).Boundary} "
                        + $"nodeLimit={profile.MaxExpandedNodes} pile={profile.MaxPileChoiceBranchesPerAction} hand={profile.MaxHandChoiceBranchesPerAction} "
                        + $"rollout={rolloutHorizon} noRoll={disableTurnBoundaryRollouts} lockedEndTurn={lockedEndTurn} allowPaid={allowPaid} allowFree={allowFree} "
                        + $"allowForced={allowForced} maxPotionUses={maxPotionUses} maxPaid={maxOptionalPaidPotions} minPotTurn={minPaidPotionTurn} tabu={turn1Tabu.IsActive} enh={enableEnhancedRetention} stop={lastStop} "
                        + $"nodes={pass.Stats.ExpandedParents} turn={pass.SearchedTurns} memberWon={pass.HasVictory} memberVCenti={memberV} mHp={key.ProjectedBattleHpLost} mPot={key.OptionalPaidPotionCount} "
                        + $"incumbentWon={bestPass.HasVictory} incumbentVCenti={incumbentV} peakRssBytes={process.PeakWorkingSet64} "
                        + $"midTurnCompactions={pass.Stats.MidTurnCompactions} betweenBatchCompactions={pass.Stats.BetweenBatchCompactions} "
                        + $"peakNextTurnCandidates={pass.Stats.PeakNextTurnCandidates} peakBatchStagedBytes={pass.Stats.PeakBatchStagedBytes} "
                        + $"compactionLiveBytesCopied={pass.Stats.CompactionLiveBytesCopied} compactionBytesReclaimed={pass.Stats.CompactionBytesReclaimed} "
                        + $"packedCap={pass.Stats.PackedStateLimitReached} nodeCap={pass.Stats.NodeArenaLimitReached} "
                        + $"emittedByteDrops={pass.Stats.EmittedByteDrops}");
                }
                if (detMode)
                {
                    // Defer unwon extension latching until a subsequent pass actually starts,
                    // so certified exhaustion or final configured passes never debit FightExtensionAllowance.
                    DeterministicStopKind detDecision = fullBudget.EvaluateDeterministicBoundary(
                        allowStagnation: true,
                        allowExtendedFirstWin: true,
                        out bool justExtended,
                        allowExtension: false);
                    fullBudget.RecordBoundaryTrace(
                        $"M{passCount}:f={fullPassCount}:mode={mode}:w={profile.BeamWidth}:cap={profile.MaxExpandedNodes}:"
                        + $"cp={pass.Stats.CommittedParents}:cc={pass.Stats.CommittedChildren}:tot={totalCommittedParents}:"
                        + $"won={(bestPass.HasVictory ? 1 : 0)}:hp={bestKey.ProjectedBattleHpLost}:pot={bestKey.OptionalPaidPotionCount}:"
                        + $"stop={lastStop}:bnd={pass.BoundaryReason}:ext={(fullBudget.IsExtended ? 1 : 0)}:"
                        + $"{(justExtended ? "just_ext=1:" : string.Empty)}det={detDecision}");
                }
                return pass;
            }

            void SetCertification(bool exhaustive, in HotPassOutcome pass)
            {
                certified |= exhaustive;
                defeatProven = exhaustive && pass.OnlyDeathRoutes && pass.Stats.IncumbentPrunes == 0;
            }

            SearchStopReason RunStage(int number, int width, int ceiling, HotEvalMode mode, bool rescue, bool singleMember = false, bool enableStructuralDedup = false, bool disableTurnBoundaryRollouts = false)
            {
                if (fullBudget.IsTakeoverRequested)
                    return SearchStopReason.None;
                long chargedWork = detMode ? totalCommittedParents : totalExpanded;
                int available = (int)(ceiling - chargedWork);
                if (available <= 0)
                    return SearchStopReason.NodeLimit;
                if (passCount > 0 && fullBudget.IsDeterministicStopTriggered)
                {
                    return fullBudget.IsSafetyWatchdogTriggered ? SearchStopReason.TimeLimit
                        : fullBudget.DetStopKind is DeterministicStopKind.Stagnation or DeterministicStopKind.HallwayEarlyStop
                            ? SearchStopReason.PlayerTarget
                            : SearchStopReason.NodeLimit;
                }
                if (passCount > 0 && (fullBudget.IsExtendedAndWon || fullBudget.IsTimeExpired))
                    return SearchStopReason.TimeLimit;
                stage = number;
                int horizon = number == 1 && !eliteOrBoss ? Stage1RolloutHorizon : Stage2RolloutHorizon;
                bool strictZero = sharedZeroPrefix;
                bool firstPrefix = strictZero && number == 1;
                int share = eliteOrBoss ? 55 : 60;
                int quota = firstPrefix ? Math.Min(64_000, available)
                    : paidPotions ? Math.Min(available, Math.Max(HotSearchConstants.MinimumTurnLayerExpandedNodes,
                        (int)((long)available * share / 100)))
                    : available;
                int phaseAWidth = firstPrefix ? Stage1AdaptiveWidth
                    : forced ? ResolveStagePotionBeamWidth(width) : width;
                HotIncumbentBound baseCleanTheftBound = globalIncumbent.HasCleanTheftIncumbent
                    ? HotIncumbentBound.None.WithCleanTheftIncumbent()
                    : HotIncumbentBound.None;
                HotIncumbentBound bound = (!strictZero || hasBaselineKey) && bestKey.OptionalPaidPotionCount > 0
                    ? globalIncumbent
                    : baseCleanTheftBound;
                bool paidTrackHasUpside = !staticPaidCeiling.IsDead && !IsPaidTrackRetired();
                bool freeTrackHasUpside = strictZero && hasZeroCostOptionalPotions && !IsZeroPaidTrackRetired();
                bool skipDeadZeroPhaseA = strictZero && !singleMember
                    && (zeroPotProvenDead || (number == 3 && !CleanWin() && !hasBaselineKey && paidPotions))
                    && SmartNeedsPaid(in baselineKey)
                    && (paidTrackHasUpside || freeTrackHasUpside);

                byte stageChoiceTier = canScaleAdaptiveStages ? (byte)Math.Clamp(number, 1, 3) : (byte)0;
                SolverSearchProfile ApplyStageChoiceCaps(SolverSearchProfile baseProfile)
                {
                    if (stageChoiceTier is 0 or 3)
                        return baseProfile;
                    int pileCap = stageChoiceTier == 1 ? 12 : 14;
                    int handCap = stageChoiceTier == 1 ? 16 : 20;
                    return baseProfile with
                    {
                        MaxPileChoiceBranchesPerAction = Math.Min(baseProfile.MaxPileChoiceBranchesPerAction, pileCap),
                        MaxHandChoiceBranchesPerAction = Math.Min(baseProfile.MaxHandChoiceBranchesPerAction, handCap),
                    };
                }

                SearchPhaseKind phaseAKind = number == 1
                    ? (strictZero ? SearchPhaseKind.BaselineNoPotion : SearchPhaseKind.BaselineRoute)
                    : (rescue || mode is HotEvalMode.Offense or HotEvalMode.DesperateRescue)
                        ? SearchPhaseKind.SeekingSurvival
                        : SearchPhaseKind.DeepeningStrategy;

                bool phaseAExhausted;
                if (skipDeadZeroPhaseA)
                {
                    phaseAExhausted = zeroPotLosslesslyExhausted;
                }
                else
                {
                    SolverSearchProfile phaseAProfile = ApplyStageChoiceCaps(firstPrefix ? SolverSearchProfile.Default : policy.Profile);
                    HotPassOutcome phaseA = RunMember(phaseAProfile with { BeamWidth = phaseAWidth, MaxExpandedNodes = quota },
                        mode, !strictZero && !smart && optional, !strictZero && optional, forced, rescue, horizon, ref bound,
                        "正在搜索路线", phaseAKind, maxPotionUses: strictZero ? 0 : -1, trackBaseline: strictZero,
                        enableStructuralDedup: enableStructuralDedup, choiceScreeningTier: stageChoiceTier,
                        disableTurnBoundaryRollouts: disableTurnBoundaryRollouts);
                    if (fullBudget.IsTakeoverRequested)
                        return SearchStopReason.None;
                    phaseAExhausted = phaseA.WasLosslesslyExhausted;
                    if (strictZero && phaseA.IsNoVictoryExhausted)
                    {
                        zeroPotProvenDead = true;
                        zeroPotLosslesslyExhausted |= phaseAExhausted;
                        if (!hasZeroCostOptionalPotions)
                            MarkZeroPaidProvenDead();
                    }
                    CheckEconomicOptimalityCompletion(in phaseA);
                    if (certified || practical)
                        return phaseA.StopReason;

                    if (phaseA.HardPotionConstraintBypassedByPrePlayVictory)
                    {
                        SetCertification(phaseAExhausted, in phaseA);
                        return phaseA.StopReason;
                    }

                    paidTrackHasUpside = !staticPaidCeiling.IsDead && !IsPaidTrackRetired();
                    freeTrackHasUpside = strictZero && hasZeroCostOptionalPotions && !IsZeroPaidTrackRetired();
                    bool smartNeedsPhaseB = SmartNeedsPaid(in baselineKey)
                        && (paidTrackHasUpside || freeTrackHasUpside);
                    if (singleMember || !smartNeedsPhaseB)
                    {
                        SetCertification(
                            phaseAExhausted
                                && (!paidPotions
                                    || ((!strictZero || !hasZeroCostOptionalPotions || IsZeroPaidTrackStrictlyRetired())
                                        && (staticPaidCeiling.IsDead || IsPaidTrackStrictlyRetired()))),
                            in phaseA);
                        return phaseA.StopReason;
                    }
                }

                if (fullBudget.IsTakeoverRequested)
                    return SearchStopReason.None;
                available = (int)(ceiling - (detMode ? totalCommittedParents : totalExpanded));
                if (available <= 0)
                    return SearchStopReason.NodeLimit;
                if (CheckHallwayEarlyStop())
                    return SearchStopReason.PlayerTarget;
                if (fullBudget.IsDeterministicStopTriggered)
                {
                    return fullBudget.IsSafetyWatchdogTriggered ? SearchStopReason.TimeLimit
                        : fullBudget.DetStopKind is DeterministicStopKind.Stagnation or DeterministicStopKind.HallwayEarlyStop
                            ? SearchStopReason.PlayerTarget
                            : SearchStopReason.NodeLimit;
                }
                if (fullBudget.IsExtendedAndWon || fullBudget.IsTimeExpired)
                    return SearchStopReason.TimeLimit;

                bool cleanWin = CleanWin();
                bool phaseBAllowPaid = paidTrackHasUpside;
                HotEvalMode paidMode = mode == HotEvalMode.Offense && cleanWin ? HotEvalMode.Balanced : mode;
                SolverSearchProfile phaseBProfile = ApplyStageChoiceCaps(policy.Profile);
                HotPassOutcome phaseB = RunMember(
                    phaseBProfile with { BeamWidth = ResolveStagePotionBeamWidth(width), MaxExpandedNodes = available },
                    paidMode, phaseBAllowPaid, true, forced, rescue && !cleanWin, horizon, ref bound, "正在评估药水路线",
                    SearchPhaseKind.EvaluatingPotions,
                    paidPhase: phaseBAllowPaid, enableStructuralDedup: enableStructuralDedup, choiceScreeningTier: stageChoiceTier,
                    disableTurnBoundaryRollouts: disableTurnBoundaryRollouts);
                if (fullBudget.IsTakeoverRequested)
                    return SearchStopReason.None;
                SetCertification(
                    phaseB.WasLosslesslyExhausted
                        && (phaseBAllowPaid || staticPaidCeiling.IsDead || IsPaidTrackStrictlyRetired()),
                    in phaseB);
                CheckEconomicOptimalityCompletion(in phaseB);
                return phaseB.StopReason;
            }

            bool stage3SkippedHopelessZero = false;
            if (!practical && !certified)
            {
                RunStage(1, stage1Width, stage1NodeCeiling, HotEvalMode.Balanced, rescue: false);
                if (!certified)
                    practical |= PracticalZeroLoss();
            }

            if (canScaleAdaptiveStages && CanContinue())
            {
                RunStage(2, stage2Width, stage2NodeCeiling, HotEvalMode.SetupAndSurvival, rescue: false);
                bool SmallTreeWin()
                {
                    int loss = Math.Max(bestKey.ProjectedBattleHpLost, bestKey.StrategicHpDeficit);
                    return CleanWin() && bestKey.AllStrategyTargetsSatisfied && !hotPolicy.HasPotentialGrowthUpside
                        && bestKey.EnemyHp <= 0 && bestKey.OptionalPaidPotionCount == 0
                        && loss * 4L < hotPolicy.InitialPlayerHp && loss < (eliteOrBoss ? 8 : 18);
                }
                bool cheapWin = !prefixTruncated
                    && totalExpanded + totalIncumbentPrunes <= 32_768
                    && totalTransitions <= 262_144
                    && SmallTreeWin()
                    && (!paidPotions || staticPaidCeiling.IsDead || IsPaidTrackRetired())
                    && (!sharedZeroPrefix || !hasZeroCostOptionalPotions || searchedFreePotionPass || IsZeroPaidTrackRetired());
                bool widenCheapWin = cheapWin && prefixPruned && !PracticalZeroLoss()
                    && Math.Max(bestKey.ProjectedBattleHpLost, bestKey.StrategicHpDeficit) > 0;
                if (!certified)
                    practical |= (cheapWin && !widenCheapWin) || PracticalZeroLoss();

                if (CanContinue())
                {
                    if (CleanWin())
                    {
                        stage3SkippedHopelessZero = sharedZeroPrefix
                            && !widenCheapWin
                            && hasBaselineKey
                            && paidPotions
                            && bestKey.OptionalPaidPotionCount > 0
                            && !IsPaidTrackRetired()
                            && (((long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti)
                                - (long)baselineKey.NetPersistentHpDeltaCenti) >= 3500L;
                        if (!stage3SkippedHopelessZero)
                        {
                            SearchStopReason stage3Stop = RunStage(3, stage3Width, stage3NodeCeiling, HotEvalMode.Balanced, rescue: false,
                                singleMember: widenCheapWin, enableStructuralDedup: widenCheapWin);
                            if (widenCheapWin && !certified && !fullBudget.IsDeterministicStopTriggered)
                                practical |= ShouldMarkPracticalAfterStage3Widen(stage3Stop, SmallTreeWin());
                        }
                    }
                    else
                    {
                        long spent = totalExpanded;
                        int remaining = (int)Math.Max(0, stage3NodeCeiling - spent);
                        int offenseCeiling = (int)(spent + Math.Min(remaining,
                            Math.Max(HotSearchConstants.MinimumTurnLayerExpandedNodes, remaining * 55L / 100)));
                        int s3OffWidth = rootHasWaterfallGiant ? Math.Min(stage3Width, 128) : stage3Width;
                        int s3ResWidth = rootHasWaterfallGiant ? Math.Min(stage3bWidth, 160) : stage3bWidth;
                        RunStage(3, s3OffWidth, offenseCeiling, HotEvalMode.Offense, rescue: !bestPass.HasVictory,
                            enableStructuralDedup: rootHasWaterfallGiant);
                        if (CanContinue() && !CleanWin())
                        {
                            bool skipStage3bRollouts = totalRolloutStats.RolloutCandidates > 0
                                && totalRolloutStats.RolloutVictoriesFound == 0;
                            RunStage(3, s3ResWidth, maxTotalNodes, HotEvalMode.DesperateRescue, rescue: !bestPass.HasVictory,
                                enableStructuralDedup: rootHasWaterfallGiant, disableTurnBoundaryRollouts: skipStage3bRollouts);
                        }
                    }
                }
            }

            bool BossTempoEligible() => hotPolicy.IsBossEncounter
                || (!bestPass.HasVictory && bestPass.HasCompletedTurnOngoing && bestKey.Survives && bestKey.EnemyHp > 0);

            bool PortfolioModeAvailable(HotEvalMode mode) => (retiredPortfolioModes & (1 << (int)mode)) == 0;

            bool BasePortfolioAllowsPaid() => optional && (!smart || SmartNeedsPaid(in baselineKey));

            bool PortfolioAllowsPaid() => BasePortfolioAllowsPaid() && !IsPaidTrackRetired() && !staticPaidCeiling.IsDead;

            HotPassOutcome RunPortfolioMember(
                SolverSearchProfile profile,
                HotEvalMode mode,
                bool zeroPaid = false,
                bool paidPhaseOverride = false,
                bool enableStructuralDedup = false,
                bool enableEnhancedRetention = false,
                bool relaxRunEndingOngoingHp = false,
                bool disableTurnBoundaryRollouts = false,
                bool forceRelaxZeroPotion = false,
                int maxOptionalPaidPotions = -1,
                int maxOptionalPotionStrategicCost = -1,
                int minPaidPotionTurn = 0,
                HotTurn1TabuFilter turn1Tabu = default,
                SearchPhaseKind? phaseKindOverride = null)
            {
                if (fullBudget.IsTakeoverRequested)
                    return default;
                bool paidTrackRetiredNow = IsPaidTrackRetired() || staticPaidCeiling.IsDead;
                bool portfolioAllowsPaid = PortfolioAllowsPaid();
                bool allowPaid = !zeroPaid && maxOptionalPaidPotions != 0 && portfolioAllowsPaid;
                bool allowFree = zeroPaid || (optional && (!smart || allowPaid || paidTrackRetiredNow || (hasZeroCostOptionalPotions && !IsZeroPaidTrackRetired())));
                bool inheritGlobalIncumbent = !turn1Tabu.IsActive
                    && minPaidPotionTurn <= 0
                    && !allowPaid
                    && bestKey.OptionalPaidPotionCount > 0;
                HotIncumbentBound bound = inheritGlobalIncumbent
                    ? globalIncumbent
                    : (globalIncumbent.HasCleanTheftIncumbent
                        ? HotIncumbentBound.None.WithCleanTheftIncumbent()
                        : HotIncumbentBound.None);
                int horizon = hotPolicy.StartTurnNumber + BossExtendedMaxSearchTurns - 1;
                if (bestPass.HasVictory)
                    horizon = Math.Min(horizon, bestKey.CombatEndedTurn + 6);

                if (forced && profile.BeamWidth < HotSearchConstants.MaxBeamWidth)
                    profile = profile with { BeamWidth = ResolveStagePotionBeamWidth(profile.BeamWidth) };
                bool isRestricted = maxOptionalPaidPotions >= 0 || maxOptionalPotionStrategicCost >= 0 || minPaidPotionTurn > 0 || turn1Tabu.IsActive;
                SearchPhaseKind memberPhaseKind = phaseKindOverride ?? (
                    turn1Tabu.IsActive ? SearchPhaseKind.ExploringAltOpenings
                    : (zeroPaid || maxOptionalPaidPotions >= 0 || maxOptionalPotionStrategicCost >= 0 || minPaidPotionTurn > 0)
                        ? SearchPhaseKind.OptimizingPotions
                    : (!CleanWin() || mode == HotEvalMode.DesperateRescue)
                        ? SearchPhaseKind.SeekingSurvival
                    : profile.BeamWidth >= 960
                        ? SearchPhaseKind.WideDeepening
                        : SearchPhaseKind.DeepeningStrategy);
                HotPassOutcome pass = RunMember(profile, mode, allowPaid, allowFree, forced, !CleanWin(),
                    mode == HotEvalMode.BaseScoreOnly ? 0 : Stage2RolloutHorizon, ref bound, "正在深度搜索路线",
                    memberPhaseKind,
                    lockedEndTurn: mode == HotEvalMode.Offense ? horizon : 0, trackBaseline: smart && !allowPaid && !isRestricted,
                    paidPhase: paidPhaseOverride && allowPaid && !CleanWin(),
                    enableStructuralDedup: enableStructuralDedup && !enableEnhancedRetention && mode != HotEvalMode.BaseScoreOnly,
                    enableEnhancedRetention: enableEnhancedRetention && mode != HotEvalMode.BaseScoreOnly,
                    relaxRunEndingOngoingHp: relaxRunEndingOngoingHp && mode != HotEvalMode.BaseScoreOnly,
                    disableTurnBoundaryRollouts: disableTurnBoundaryRollouts,
                    forceRelaxZeroPotion: forceRelaxZeroPotion && allowPaid,
                    maxOptionalPaidPotions: allowPaid ? maxOptionalPaidPotions : -1,
                    maxOptionalPotionStrategicCost: allowPaid ? maxOptionalPotionStrategicCost : -1,
                    minPaidPotionTurn: allowPaid ? minPaidPotionTurn : 0,
                    turn1Tabu: turn1Tabu);
                if (fullBudget.IsTakeoverRequested)
                    return pass;
                if (pass.Stats.HardCapacityLimitReached && !zeroPaid && !isRestricted)
                    retiredPortfolioModes |= 1 << (int)mode;
                if (!allowPaid && (allowFree || !hasZeroCostOptionalPotions) && !isRestricted && pass.IsNoVictoryExhausted)
                    MarkZeroPaidProvenDead();
                bool certifiesFullPolicy = !isRestricted
                    && (CanCertifyPortfolioPass(pass.WasLosslesslyExhausted, paidPotions, portfolioAllowsPaid, allowPaid)
                        || (pass.WasLosslesslyExhausted && !allowPaid && (allowFree || !hasZeroCostOptionalPotions)
                            && (staticPaidCeiling.IsDead || IsPaidTrackStrictlyRetired())));
                SetCertification(certifiesFullPolicy, in pass);
                CheckEconomicOptimalityCompletion(in pass);
                return pass;
            }

            bool HasSuffixLnsUpside()
            {
                if (!bestPass.HasBest || bestTrace.IsEmpty)
                    return false;
                if (IsEconomicallyOptimal() || HasCleanZeroLossPortfolioWin(bestPass.HasVictory, in bestKey, in hotPolicy))
                    return false;
                if (!CleanWin())
                    return true;
                int avoidableHpLost = bestKey.ProjectedBattleHpLost - hotPolicy.BattleHpLostSoFar;
                return avoidableHpLost > 0
                    || bestKey.StrategicHpDeficit > 0
                    || bestKey.OptionalPaidPotionCount > 0
                    || hotPolicy.HasPotentialGrowthUpside
                    || (hotPolicy.HasAnyStrategyTargets && !bestKey.AllStrategyTargetsSatisfied);
            }

            bool HasZeroHpLossPaidOnlyUpside() => IsPaidTrackRetired()
                && bestKey.OptionalPaidPotionCount > 0;

            List<HotSuffixJobKey> suffixExecutedJobs = new(24);

            const int SuffixPhaseUnwonWinPolish = -2;
            const int SuffixPhaseEarlyPotionTrim = -1;
            const int SuffixPhaseBaseline = 0;
            const int SuffixPhaseEnhanced = 1;
            const int SuffixPhaseDeep = 2;
            const int SuffixPhasePromotedNoRolloutRefine = 3;
            const int SuffixPhaseExtraTurnT1 = 4;
            const int SuffixPhaseTabuRefine = 5;
            const int SuffixPhaseDelayedRefine = 6;
            const int SuffixPhaseHighDeficitBossRefine = 7;

            void RunSuffixLns(
                Func<bool> canContinuePortfolio,
                int suffixPhase,
                HotEvalMode promotedRefineMode = HotEvalMode.Balanced,
                bool promotedRelaxZeroPotion = false)
            {
                if (!canContinuePortfolio() || !HasSuffixLnsUpside())
                    return;

                HotStepTrace lastVerifiedSuffixTrace = default;
                HotRouteKey lastVerifiedSuffixKey = default;
                bool hasLastVerifiedSuffix = false;

                bool RunSuffixJob(
                    in HotStepTrace sourceTrace,
                    int prefixStepCount,
                    int boundaryOrdinal,
                    SolverSearchProfile profile,
                    HotEvalMode mode,
                    bool allowAdditionalPaidPotions,
                    string jobTag,
                    bool enableEnhancedRetention = false,
                    bool disableTurnBoundaryRollouts = false,
                    bool forceRelaxZeroPotion = false,
                    int minPaidPotionTurn = 0,
                    bool respectPostVictoryTurnCap = false)
                {
                    hasLastVerifiedSuffix = false;
                    if (!canContinuePortfolio() || !HasSuffixLnsUpside())
                        return false;

                    if (!HotSuffixLns.TryReplayPrefixCheckpoint(
                            rootBundle, in hotPolicy, rootPotionCosts, in sourceTrace, prefixStepCount, boundaryOrdinal,
                            out HotSuffixCheckpointSeed seed))
                    {
                        return false;
                    }

                    if (!allowAdditionalPaidPotions
                        && hotPolicy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
                        && seed.ExplicitPotionCount < hotPolicy.MinimumRequiredPotionUses)
                    {
                        return false;
                    }

                    bool hasRemainingPaidPotion = (hotPolicy.PaidOptionalSlotMask & ~seed.PotionMask) != 0
                        || seed.State.CombatGeneratedPotionMask != 0
                        || ((hotPolicy.HasAlchemizeInDeck || hotPolicy.HasForcedEntropicBrew) && !hotPolicy.HasSozu);
                    bool paidTrackRetiredNow = IsPaidTrackRetired() || staticPaidCeiling.IsDead;
                    bool suffixAllowPaid = allowAdditionalPaidPotions
                        && BasePortfolioAllowsPaid()
                        && !paidTrackRetiredNow
                        && hasRemainingPaidPotion;
                    bool suffixAllowFree = optional && (!smart || suffixAllowPaid || !allowAdditionalPaidPotions || paidTrackRetiredNow);
                    bool suffixEnhancedRetention = enableEnhancedRetention && mode != HotEvalMode.BaseScoreOnly;

                    if (forced && profile.BeamWidth < HotSearchConstants.MaxBeamWidth)
                        profile = profile with { BeamWidth = ResolveStagePotionBeamWidth(profile.BeamWidth) };

                    bool effRelaxZero = forceRelaxZeroPotion && suffixAllowPaid;
                    int effMinPotTurn = suffixAllowPaid ? minPaidPotionTurn : 0;
                    int suffixLockedEndTurn = 0;
                    if (mode == HotEvalMode.Offense && !respectPostVictoryTurnCap)
                    {
                        int horizon = hotPolicy.StartTurnNumber + BossExtendedMaxSearchTurns - 1;
                        if (bestPass.HasVictory)
                            horizon = Math.Min(horizon, bestKey.CombatEndedTurn + 6);
                        suffixLockedEndTurn = horizon;
                    }

                    HotSuffixJobKey jobKey = BuildSuffixJobKey(
                        in seed.StateHash, seed.PotionMask, seed.PotionStrategicCost, suffixAllowPaid, mode,
                        profile.BeamWidth, suffixEnhancedRetention, disableTurnBoundaryRollouts, effRelaxZero,
                        effMinPotTurn, profile.MaxExpandedNodes, suffixLockedEndTurn);
                    for (int i = 0; i < suffixExecutedJobs.Count; i++)
                    {
                        if (suffixExecutedJobs[i].Equals(jobKey))
                            return false;
                    }
                    suffixExecutedJobs.Add(jobKey);

                    cancellationToken.ThrowIfCancellationRequested();
                    if (fullBudget.IsTakeoverRequested)
                        return false;
                    PreserveIncumbent();
                    if (passCount > 0)
                        ResetSearchStateForNextPass(nodeArena, mainStateArena, compactStateArena, tt, expander);

                    retention.RelaxZeroPotionReserve = (suffixAllowPaid && !CleanWin()) || effRelaxZero;
                    retention.MinZeroPotionReservePercent = retention.RelaxZeroPotionReserve ? 25 : 0;
                    retention.EnableEnhancedSigAndBuckets = suffixEnhancedRetention;

                    SearchPhaseKind suffixPhaseKind = suffixPhase == SuffixPhaseExtraTurnT1
                        ? SearchPhaseKind.ExploringAltOpenings
                        : SearchPhaseKind.RefiningEndgame;
                    int suffixFocusTurn = suffixPhaseKind == SearchPhaseKind.RefiningEndgame
                        ? seed.CheckpointTurn
                        : 0;

                    HotIncumbentBound suffixBound = (!suffixAllowPaid
                            && seed.OptionalPaidPotionCount == 0
                            && bestKey.OptionalPaidPotionCount > 0)
                        ? globalIncumbent
                        : (globalIncumbent.HasCleanTheftIncumbent
                            ? HotIncumbentBound.None.WithCleanTheftIncumbent()
                            : HotIncumbentBound.None);
                    if (detMode && profile.MaxExpandedNodes > 0)
                    {
                        DeterministicStopKind preSuffixDecision = fullBudget.EvaluateDeterministicBoundary(
                            allowStagnation: false,
                            allowExtendedFirstWin: false,
                            out bool preSuffixExtended,
                            allowExtension: true);
                        if (preSuffixExtended)
                        {
                            fullBudget.RecordBoundaryTrace(
                                $"S{passCount + 1}:f={fullPassCount}:tot={totalCommittedParents}:won={(bestPass.HasVictory ? 1 : 0)}:ev=extend");
                        }
                        if (preSuffixDecision != DeterministicStopKind.None)
                            return false;
                    }
                    fullBudget.BeginDeterministicPass(isFullPass: false);
                    HotPassOutcome suffixPass = RunBeamPass(
                        rootBundle,
                        in hotPolicy,
                        in evalLookup,
                        rootPotionCosts,
                        profile,
                        fullBudget,
                        nodeArena,
                        ref mainStateArena,
                        ref compactStateArena,
                        tt,
                        retention,
                        expander,
                        rolloutEvaluator,
                        profile.BeamWidth,
                        profile.MaxExpandedNodes,
                        allowPaidOptionalPotions: suffixAllowPaid,
                        allowZeroCostOptionalPotions: suffixAllowFree,
                        allowForcedPotions: forced,
                        maxPotionUses: -1,
                        disableTt: disableTt,
                        evalMode: mode,
                        preferPotionBuckets: suffixAllowPaid,
                        ref suffixBound,
                        progressCallback,
                        phaseLabel: "正在后缀精修路线",
                        reviewedOffset: totalExpanded,
                        enableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts && !disableTurnBoundaryRollouts,
                        rolloutHorizonTurns: Stage2RolloutHorizon,
                        allowDeathSaveRescue: !CleanWin(),
                        lockedEndTurn: suffixLockedEndTurn,
                        firstRoute: null,
                        enableChoiceLookahead: mode != HotEvalMode.BaseScoreOnly,
                        enableEnhancedRetention: suffixEnhancedRetention,
                        checkpointSeed: seed,
                        minPaidPotionTurn: effMinPotTurn,
                        livePreview: livePreview,
                        phaseKind: suffixPhaseKind,
                        phaseFocusTurn: suffixFocusTurn,
                        totalTransitionsOffset: totalTransitions,
                        totalChoicesOffset: totalChoices,
                        totalAllocatedOffset: totalAllocated,
                        externalZeroPaidUpperBound: globalZeroPaidUpperBound,
                        externalPaidUpperBound: globalPaidUpperBound,
                        passIndex: passCount + 1,
                        totalTtPrunesOffset: totalTtPrunes,
                        safeWinTracker: safeWinTracker,
                        reviewedCommittedOffset: totalCommittedParents);

                    AccumulatePassTotals(suffixPass, ref totalExpanded, ref totalTransitions, ref totalChoices, ref totalAllocated,
                        ref totalGen0, ref totalGen1, ref totalGen2, ref totalGcPause, ref passCount, ref totalRolloutStats);
                    totalCommittedParents += suffixPass.Stats.CommittedParents;
                    totalCommittedChildren += suffixPass.Stats.CommittedChildren;
                    ObservePassMemoryPeaks(in suffixPass);
                    // Suffix jobs do not increment fullPassCount; anchor refresh & boundary evaluation run
                    // strictly AFTER TryVerifyJoinedRouteFromRoot verifies the joined route from root.
                    fullBudget.SyncDeterministicCommittedParents(totalCommittedParents);
                    if (passCount >= 1)
                        fullBudget.ArmStagnationAfterPass();
                    if (fullBudget.IsTakeoverRequested)
                        return false;
                    totalTtPrunes += suffixPass.Stats.TranspositionPrunes;
                    totalDupPrunes += suffixPass.Stats.DuplicateCardsPruned;
                    totalStageWall += suffixPass.Stats.StageWallTicks;
                    totalCommitWall += suffixPass.Stats.CommitWallTicks;
                    totalPruneMidWall += suffixPass.Stats.PruneMidWallTicks;
                    totalPruneTurnWall += suffixPass.Stats.PruneTurnWallTicks;
                    totalCompactWall += suffixPass.Stats.CompactWallTicks;
                    totalStandPatWall += suffixPass.Stats.StandPatWallTicks;
                    totalChoiceTreeCpu += suffixPass.Stats.ChoiceTreeCpuTicks;
                    totalChoiceProbeCpu += suffixPass.Stats.ChoiceProbeCpuTicks;
                    totalPackHashCpu += suffixPass.Stats.PackHashCpuTicks;
                    totalEvalCpu += suffixPass.Stats.EvalCpuTicks;
                    totalNonChoiceStepCpu += suffixPass.Stats.NonChoiceStepCpuTicks;
                    lastStop = suffixPass.StopReason;
                    actionLimitTruncations += suffixPass.Stats.ActionLimitTruncations;

                    bool promoted = false;
                    bool verifiedOk = false;
                    // Strict victory-only promotion gate: never overwrite a losing fallback with an unverified
                    // ongoing suffix that could burn paid potions before still losing on deployment.
                    bool eligibleCandidate = suffixPass.HasBest
                        && suffixPass.BestNodeId >= 0
                        && suffixPass.HasVictory;
                    if (eligibleCandidate)
                    {
                        HotStepTrace suffixTrace = HotStepTrace.ExtractFromArena(nodeArena, suffixPass.BestNodeId, seed.CheckpointTurn);
                        if (!suffixTrace.IsEmpty)
                        {
                            HotStepTrace joinedTrace = HotStepTrace.Concat(in sourceTrace, seed.PrefixStepCount, in suffixTrace);
                            HotRouteKey suffixBestKey = suffixPass.BestKey;
                            if (HotSuffixLns.TryVerifyJoinedRouteFromRoot(
                                    rootBundle, in hotPolicy, in evalLookup, rootPotionCosts, in joinedTrace, mode,
                                    in suffixBestKey, out HotRouteKey verifiedKey))
                            {
                                verifiedOk = true;
                                lastVerifiedSuffixTrace = joinedTrace;
                                lastVerifiedSuffixKey = verifiedKey;
                                hasLastVerifiedSuffix = true;
                                if (verifiedKey.Won && verifiedKey.Survives && verifiedKey.ExplicitPotionCount == 0
                                    && HotPotionPolicy.SatisfiesHardConstraints(in verifiedKey, in hotPolicy)
                                    && (!hasBaselineKey || HotRouteQuality.IsBetterAcrossMembers(in verifiedKey, in baselineKey, in hotPolicy)))
                                {
                                    baselineKey = verifiedKey;
                                    hasBaselineKey = true;
                                    HotEvaluator.TryUpdateCertifiedIncumbent(ref globalIncumbent, in baselineKey, in hotPolicy);
                                }
                                if (verifiedKey.Won)
                                {
                                    HotEvaluator.TryUpdateCertifiedIncumbent(ref globalIncumbent, in verifiedKey, in hotPolicy);
                                    if (verifiedKey.Survives
                                        && (!detMode || HotPotionPolicy.SatisfiesHardConstraints(in verifiedKey, in hotPolicy)))
                                    {
                                        fullBudget.NotifyVictory();
                                        safeWinTracker?.ObserveKey(in verifiedKey);
                                    }
                                }

                                HotPassOutcome verifiedOutcome = suffixPass with
                                {
                                    BestNodeId = -1,
                                    BestKey = verifiedKey,
                                    HasBest = true,
                                    HasVictory = verifiedKey.Won,
                                    SearchedTurns = Math.Max(1, (int)verifiedKey.RouteTurn - hotPolicy.StartTurnNumber + 1),
                                    WasLosslesslyExhausted = false,
                                };

                                if (IsBetterPassOutcome(in verifiedOutcome, in bestPass, in hotPolicy))
                                {
                                    int nextPotionHpSaved = verifiedKey.OptionalPaidPotionCount > 0
                                        ? HotPotionPolicy.HpSavedWholeHp(in baselineKey, in verifiedKey)
                                        : 0;
                                    HotMaterializeMetrics verifiedMetrics = new(
                                        ExpandedNodes: verifiedOutcome.Stats.ExpandedParents,
                                        TotalExpandedNodes: totalExpanded,
                                        TransitionCount: verifiedOutcome.Stats.Transitions,
                                        TotalTransitionCount: totalTransitions,
                                        ChoiceBranchesEvaluated: verifiedOutcome.Stats.ChoiceBranches,
                                        TotalChoiceBranchesEvaluated: totalChoices,
                                        DuplicateCardBranchesPruned: verifiedOutcome.Stats.DuplicateCardsPruned,
                                        TranspositionBranchesPruned: verifiedOutcome.Stats.TranspositionPrunes,
                                        PrimaryIncumbentBranchesPruned: verifiedOutcome.Stats.IncumbentPrunes,
                                        PrimaryIncumbentUpdates: verifiedOutcome.PrimaryIncumbentUpdates,
                                        StandPatProbes: verifiedOutcome.Stats.StandPatProbes,
                                        EndTurnPrefixCaptures: verifiedOutcome.Stats.EndTurnPrefixCaptures,
                                        EndTurnPrefixReuses: verifiedOutcome.Stats.EndTurnPrefixReuses,
                                        ParallelExpansionWaves: verifiedOutcome.Stats.ParallelWaves,
                                        ParallelExpansionWorkItems: verifiedOutcome.Stats.ParallelWorkItems,
                                        MaxParallelExpansionConcurrency: verifiedOutcome.Stats.MaxConcurrency,
                                        TranspositionCount: verifiedOutcome.PeakTranspositionCount,
                                        TranspositionLimitBypasses: tt.LimitBypasses,
                                        StandPatCacheCount: verifiedOutcome.PeakStandPatCacheCount,
                                        SearchedTurns: verifiedOutcome.SearchedTurns,
                                        BoundaryReason: verifiedKey.Won
                                            ? SearchBoundaryReason.None
                                            : ResolveEffectiveBoundaryReason(in verifiedOutcome),
                                        OnlyDeathRoutesFound: verifiedOutcome.OnlyDeathRoutes,
                                        WorkerAllocatedBytes: verifiedOutcome.Stats.WorkerAllocatedBytes,
                                        TotalWorkerAllocatedBytes: totalAllocated,
                                        Gen0Collections: verifiedOutcome.Gen0,
                                        Gen1Collections: verifiedOutcome.Gen1,
                                        Gen2Collections: verifiedOutcome.Gen2,
                                        GcPauseDuration: verifiedOutcome.GcPause,
                                        Elapsed: verifiedOutcome.Elapsed,
                                        TotalSearchElapsed: requestClock.Elapsed,
                                        PotionHpSaved: nextPotionHpSaved,
                                        PotionHpRequired: verifiedKey.OptionalPotionStrategicCost,
                                        PotionBranchesRejected: potionBranchesRejected,
                                        WasLosslesslyExhausted: false,
                                        StopReason: verifiedOutcome.StopReason);

                                    materializedBest = HotPlanMaterializer.MaterializeFromSteps(
                                        root,
                                        displayNames,
                                        battleDamage,
                                        policy,
                                        rootBundle,
                                        in hotPolicy,
                                        rootPotionCosts,
                                        joinedTrace.Actions,
                                        joinedTrace.Choices,
                                        in verifiedKey,
                                        in verifiedMetrics);
                                    HotStepTrace prevBestTrace = bestTrace;
                                    HotRouteKey prevBestKey = bestKey;
                                    bool prevBestWon = bestPass.HasVictory;
                                    bool prevBestCompleted = bestPass.HasCompletedTurnOngoing;

                                    bestPass = verifiedOutcome;
                                    bestKey = verifiedKey;
                                    bestTrace = joinedTrace;
                                    bestTraceMode = mode;
                                    bestFirstTurnSig = HotSuffixLns.ComputeFirstTurnPrefixSignature(in bestTrace, out bestFirstTurnPotions);
                                    bestTwoTurnSig = HotSuffixLns.ComputeTwoTurnPrefixSignature(in bestTrace, out _);
                                    if (!prevBestTrace.IsEmpty)
                                        ConsiderSecondaryTrace(in prevBestTrace, in prevBestKey, prevBestWon, prevBestCompleted);
                                    potionHpSaved = nextPotionHpSaved;
                                    CheckEconomicOptimalityCompletion(in verifiedOutcome);
                                    promoted = true;
                                    if (livePreview != null
                                        && materializedBest != null
                                        && livePreview.TryPromoteFromResult(
                                            materializedBest,
                                            in verifiedKey,
                                            verifiedKey.Won,
                                            completedOngoing: true,
                                            completedTurn: verifiedKey.RouteTurn))
                                    {
                                        livePreview.PublishProgress(
                                            currentTurn: Math.Max(hotPolicy.StartTurnNumber, (int)verifiedKey.RouteTurn),
                                            completedTurnLayers: Math.Max(0, verifiedOutcome.SearchedTurns),
                                            playDepth: 0,
                                            expandedNodes: suffixPass.Stats.ExpandedParents,
                                            reviewedWorldlines: totalExpanded,
                                            maxNodes: profile.MaxExpandedNodes,
                                            frontierNodes: 0,
                                            endedNodes: 0,
                                            phaseLabel: "正在后缀精修路线",
                                            phaseKind: suffixPhaseKind,
                                            phaseFocusTurn: suffixFocusTurn,
                                            requestBudgetMs: (int)Math.Min(int.MaxValue, fullBudget.SoftTimeBudgetMilliseconds),
                                            fallbackInterim: null,
                                            force: true,
                                            passIndex: passCount,
                                            transpositionPrunes: totalTtPrunes,
                                            activeTranspositionEntries: tt.ActiveEntryCount);
                                    }
                                }
                                else if (verifiedKey.Won && verifiedKey.Survives)
                                {
                                    ConsiderSecondaryTrace(in joinedTrace, in verifiedKey, candidateWon: true, candidateHasCompletedTurn: true);
                                }
                            }
                        }
                    }

                    if (policy.MeasurePhasePerformance || policy.DetailedDiagnostics || suffixPass.Stats.HardCapacityLimitReached)
                    {
                        long incumbentV = (long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti;
                        long suffixV = suffixPass.HasBest
                            ? (long)suffixPass.BestKey.NetPersistentHpDeltaCenti - suffixPass.BestKey.NetPotionOpportunityCostCenti
                            : long.MinValue;
                        policy.Diagnostics.Info(
                            $"[HotSearchSuffixLns] job={jobTag} cpTurn={seed.CheckpointTurn} ord={boundaryOrdinal} "
                            + $"mode={mode} width={profile.BeamWidth} allowPaid={suffixAllowPaid} minPot={effMinPotTurn} enh={suffixEnhancedRetention} noRoll={disableTurnBoundaryRollouts} stop={suffixPass.StopReason} "
                            + $"nodes={suffixPass.Stats.ExpandedParents} ms={suffixPass.Elapsed.TotalMilliseconds:F1} "
                            + $"suffixWon={suffixPass.HasVictory} suffixVCenti={suffixV} sHp={suffixPass.BestKey.ProjectedBattleHpLost} sPot={suffixPass.BestKey.OptionalPaidPotionCount} verified={verifiedOk} "
                            + $"promoted={promoted} incumbentWon={bestPass.HasVictory} incumbentVCenti={incumbentV}");
                    }

                    if (detMode)
                    {
                        DeterministicStopKind detDecision = fullBudget.EvaluateDeterministicBoundary(
                            allowStagnation: true,
                            allowExtendedFirstWin: true,
                            out bool justExtended,
                            allowExtension: false);
                        fullBudget.RecordBoundaryTrace(
                            $"S{passCount}:f={fullPassCount}:mode={mode}:w={profile.BeamWidth}:"
                            + $"cp={suffixPass.Stats.CommittedParents}:cc={suffixPass.Stats.CommittedChildren}:tot={totalCommittedParents}:"
                            + $"ver={(verifiedOk ? 1 : 0)}:won={(bestPass.HasVictory ? 1 : 0)}:hp={bestKey.ProjectedBattleHpLost}:pot={bestKey.OptionalPaidPotionCount}:"
                            + $"stop={suffixPass.StopReason}:ext={(fullBudget.IsExtended ? 1 : 0)}:"
                            + $"{(justExtended ? "just_ext=1:" : string.Empty)}det={detDecision}");
                    }

                    return promoted;
                }

                if (suffixPhase == SuffixPhaseExtraTurnT1)
                {
                    if (!hasExtraTurnT1Trace)
                        return;
                    Span<int> extraBounds = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
                    int extraCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in extraTurnT1Trace, extraBounds);
                    if (extraCount < 1)
                        return;
                    HotStepTrace extraSnap = extraTurnT1Trace;
                    HotStepTrace bestExtraTrace = default;
                    HotRouteKey bestExtraKey = default;
                    bool hasBestExtra = false;
                    if (canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in extraSnap,
                            extraBounds[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 220_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "extraturn-T1-bal480",
                            enableEnhancedRetention: true);
                        if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives)
                        {
                            bestExtraTrace = lastVerifiedSuffixTrace;
                            bestExtraKey = lastVerifiedSuffixKey;
                            hasBestExtra = true;
                        }
                    }
                    // Skip further T1 extra-turn spend when Balanced already shows T1 extra turn is far off incumbent (>20V worse).
                    long bestNowV = (long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti;
                    long extraNowV = hasBestExtra
                        ? (long)bestExtraKey.NetPersistentHpDeltaCenti - bestExtraKey.NetPotionOpportunityCostCenti
                        : long.MinValue;
                    if (hasBestExtra && extraNowV >= bestNowV - 2000L && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in extraSnap,
                            extraBounds[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 220_000),
                            HotEvalMode.SetupAndSurvival,
                            allowAdditionalPaidPotions: true,
                            jobTag: "extraturn-T1-setup480",
                            enableEnhancedRetention: true,
                            forceRelaxZeroPotion: true);
                        if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives
                            && HotRouteQuality.IsBetterAcrossMembers(in lastVerifiedSuffixKey, in bestExtraKey, in hotPolicy))
                        {
                            bestExtraTrace = lastVerifiedSuffixTrace;
                            bestExtraKey = lastVerifiedSuffixKey;
                        }

                        // Chain T2/T3 refinement on competitive T1 extra-turn routes (within 10V of incumbent).
                        bestNowV = (long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti;
                        extraNowV = (long)bestExtraKey.NetPersistentHpDeltaCenti - bestExtraKey.NetPotionOpportunityCostCenti;
                        if (extraNowV >= bestNowV - 1000L && canContinuePortfolio() && HasSuffixLnsUpside())
                        {
                            HotStepTrace chainSnap = bestExtraTrace;
                            int chainCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in chainSnap, extraBounds);
                            bool chainAllowPaid = bestExtraKey.OptionalPaidPotionCount == 0;
                            if (chainCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                            {
                                bool promotedT2 = RunSuffixJob(
                                    in chainSnap,
                                    extraBounds[1],
                                    boundaryOrdinal: 2,
                                    SolverSearchProfile.Wide(480, 200_000),
                                    HotEvalMode.Balanced,
                                    allowAdditionalPaidPotions: chainAllowPaid,
                                    jobTag: "extraturn-T2-bal480",
                                    enableEnhancedRetention: true);
                                if (promotedT2)
                                {
                                    chainSnap = bestTrace;
                                    chainCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                        rootBundle, in hotPolicy, rootPotionCosts, in chainSnap, extraBounds);
                                    chainAllowPaid = bestKey.OptionalPaidPotionCount == 0;
                                }
                                else if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives
                                    && HotRouteQuality.IsBetterAcrossMembers(in lastVerifiedSuffixKey, in bestExtraKey, in hotPolicy))
                                {
                                    chainSnap = lastVerifiedSuffixTrace;
                                    bestExtraKey = lastVerifiedSuffixKey;
                                    chainCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                        rootBundle, in hotPolicy, rootPotionCosts, in chainSnap, extraBounds);
                                    chainAllowPaid = bestExtraKey.OptionalPaidPotionCount == 0;
                                }
                            }
                            if (chainCount >= 3 && canContinuePortfolio() && HasSuffixLnsUpside())
                            {
                                RunSuffixJob(
                                    in chainSnap,
                                    extraBounds[2],
                                    boundaryOrdinal: 3,
                                    SolverSearchProfile.Wide(480, 180_000),
                                    HotEvalMode.Balanced,
                                    allowAdditionalPaidPotions: chainAllowPaid,
                                    jobTag: "extraturn-T3-bal480",
                                    enableEnhancedRetention: true);
                            }
                        }
                    }
                    return;
                }

                if (suffixPhase == SuffixPhaseTabuRefine)
                {
                    if (!hasTabuWinTrace)
                        return;
                    Span<int> tBounds = stackalloc int[8];
                    HotStepTrace tSnap = tabuWinTrace;
                    int tCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in tSnap, tBounds);
                    bool allowPaidTabu = tabuWinAllowPaidSuffix;
                    HotStepTrace bestTabuSuffixTrace = tSnap;
                    HotRouteKey bestTabuSuffixKey = default;
                    bool hasBestTabuSuffix = false;
                    bool promotedTabu = false;
                    if (tCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        bool promotedT1 = RunSuffixJob(
                            in tSnap,
                            tBounds[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 48_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: allowPaidTabu,
                            jobTag: "tabu-T1-bal480-enh",
                            enableEnhancedRetention: true);
                        if (promotedT1)
                        {
                            promotedTabu = true;
                            bestTabuSuffixTrace = bestTrace;
                            bestTabuSuffixKey = bestKey;
                            hasBestTabuSuffix = true;
                        }
                        else if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives)
                        {
                            bestTabuSuffixTrace = lastVerifiedSuffixTrace;
                            bestTabuSuffixKey = lastVerifiedSuffixKey;
                            hasBestTabuSuffix = true;
                        }
                    }
                    if (hasBestTabuSuffix)
                    {
                        tSnap = bestTabuSuffixTrace;
                        tCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in tSnap, tBounds);
                    }
                    HotStepTrace t2SeedSnap = tSnap;
                    int t2SeedBound = tCount >= 2 ? tBounds[1] : 0;
                    bool hasT2Seed = tCount >= 2;
                    if (tCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        bool promotedT2 = RunSuffixJob(
                            in tSnap,
                            tBounds[1],
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(480, 180_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: allowPaidTabu,
                            jobTag: "tabu-T2-bal480-enh",
                            enableEnhancedRetention: true);
                        if (promotedT2)
                        {
                            promotedTabu = true;
                            tSnap = bestTrace;
                            bestTabuSuffixKey = bestKey;
                            hasBestTabuSuffix = true;
                            tCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in tSnap, tBounds);
                        }
                        else if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives
                            && (!hasBestTabuSuffix || HotRouteQuality.IsBetterAcrossMembers(in lastVerifiedSuffixKey, in bestTabuSuffixKey, in hotPolicy)))
                        {
                            tSnap = lastVerifiedSuffixTrace;
                            bestTabuSuffixKey = lastVerifiedSuffixKey;
                            hasBestTabuSuffix = true;
                            tCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in tSnap, tBounds);
                        }
                    }
                    long bestNowVTabu = (long)bestKey.NetPersistentHpDeltaCenti - bestKey.NetPotionOpportunityCostCenti;
                    long bestTabuV = hasBestTabuSuffix
                        ? (long)bestTabuSuffixKey.NetPersistentHpDeltaCenti - bestTabuSuffixKey.NetPotionOpportunityCostCenti
                        : long.MinValue;
                    bool competitiveTabu = promotedTabu || (hasBestTabuSuffix && bestTabuV >= bestNowVTabu - 1500L);
                    HotStepTrace offT2Trace = default;
                    bool hasOffT2Trace = false;
                    if (!promotedTabu && competitiveTabu && hasT2Seed && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        bool promotedT2Off = RunSuffixJob(
                            in t2SeedSnap,
                            t2SeedBound,
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(480, 180_000),
                            HotEvalMode.Offense,
                            allowAdditionalPaidPotions: allowPaidTabu,
                            jobTag: "tabu-T2-off480-enh",
                            enableEnhancedRetention: true,
                            respectPostVictoryTurnCap: true);
                        if (promotedT2Off)
                        {
                            promotedTabu = true;
                            offT2Trace = bestTrace;
                            hasOffT2Trace = true;
                        }
                        else if (hasLastVerifiedSuffix && lastVerifiedSuffixKey.Won && lastVerifiedSuffixKey.Survives)
                        {
                            offT2Trace = lastVerifiedSuffixTrace;
                            hasOffT2Trace = true;
                        }
                    }
                    bool promotedFromOffT3 = false;
                    if (hasOffT2Trace && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        Span<int> offBounds = stackalloc int[8];
                        int offCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in offT2Trace, offBounds);
                        if (offCount >= 3)
                        {
                            promotedFromOffT3 = RunSuffixJob(
                                in offT2Trace,
                                offBounds[2],
                                boundaryOrdinal: 3,
                                SolverSearchProfile.Wide(480, 160_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: allowPaidTabu,
                                jobTag: "tabu-T3-offseed-bal480-enh",
                                enableEnhancedRetention: true);
                        }
                    }
                    if ((promotedTabu || (!promotedFromOffT3 && competitiveTabu)) && tCount >= 3 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in tSnap,
                            tBounds[2],
                            boundaryOrdinal: 3,
                            SolverSearchProfile.Wide(480, 160_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: allowPaidTabu,
                            jobTag: "tabu-T3-bal480-enh",
                            enableEnhancedRetention: true);
                    }
                    return;
                }

                if (suffixPhase == SuffixPhaseDelayedRefine)
                {
                    if (!hasDelayedWinTrace)
                        return;
                    Span<int> dBounds = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
                    HotStepTrace dSnap = delayedWinTrace;
                    int dCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in dSnap, dBounds);
                    if (dCount < 1)
                        return;
                    int targetIdx = Math.Clamp(delayedWinMinPotTurn - hotPolicy.StartTurnNumber - 1, 0, dCount - 1);
                    if (canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        bool promotedD = RunSuffixJob(
                            in dSnap,
                            dBounds[targetIdx],
                            boundaryOrdinal: targetIdx + 1,
                            SolverSearchProfile.Wide(480, 200_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: $"delayed-T{targetIdx + 1}-bal480-enh",
                            enableEnhancedRetention: true,
                            minPaidPotionTurn: delayedWinMinPotTurn);
                        if (promotedD)
                        {
                            dSnap = bestTrace;
                            dCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in dSnap, dBounds);
                        }
                    }
                    int earlierIdx = targetIdx - 1;
                    if (earlierIdx >= 0 && earlierIdx < dCount && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in dSnap,
                            dBounds[earlierIdx],
                            boundaryOrdinal: earlierIdx + 1,
                            SolverSearchProfile.Wide(480, 180_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: $"delayed-T{earlierIdx + 1}-bal480-enh",
                            enableEnhancedRetention: true,
                            minPaidPotionTurn: delayedWinMinPotTurn);
                    }
                    return;
                }

                if (suffixPhase == SuffixPhaseHighDeficitBossRefine)
                {
                    Span<int> hBounds = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
                    int hCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, hBounds);
                    bool allowPaidSuffix = bestKey.OptionalPaidPotionCount > 0;
                    bool RefineAt(Span<int> curBounds, int idx, SolverSearchProfile prof, HotEvalMode m, bool noRoll, string tag)
                    {
                        if (idx < 0 || idx >= hCount || !canContinuePortfolio() || !HasSuffixLnsUpside())
                            return false;
                        HotStepTrace snap = bestTrace;
                        if (RunSuffixJob(
                                in snap, curBounds[idx], idx + 1,
                                prof, m,
                                allowAdditionalPaidPotions: allowPaidSuffix,
                                jobTag: tag,
                                enableEnhancedRetention: false,
                                disableTurnBoundaryRollouts: noRoll,
                                forceRelaxZeroPotion: promotedRelaxZeroPotion))
                        {
                            hCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, curBounds);
                            allowPaidSuffix = bestKey.OptionalPaidPotionCount > 0;
                            return true;
                        }
                        return false;
                    }

                    // Focused early-to-mid mode-matched pure-evaluator suffix sweep (T2..T6) for high-deficit
                    // bosses where Balanced W480 failed to win, so DesperateRescue/Offense openings get early
                    // turn refinement before Stage 4 returns to Balanced passes.
                    int earlyEnd = Math.Min(hCount, 6);
                    for (int idx = 1; idx < earlyEnd && canContinuePortfolio() && HasSuffixLnsUpside(); idx++)
                    {
                        if (RefineAt(hBounds, idx, SolverSearchProfile.Default with { BeamWidth = 480, MaxExpandedNodes = 220_000 },
                                promotedRefineMode, noRoll: true,
                                $"hdBoss-T{idx + 1}-{promotedRefineMode}-480"))
                        {
                            earlyEnd = Math.Min(hCount, 6);
                        }
                    }
                    return;
                }

                if (suffixPhase == SuffixPhasePromotedNoRolloutRefine)
                {
                    Span<int> pBounds = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
                    int pCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, pBounds);
                    bool allowPaidSuffix = bestKey.OptionalPaidPotionCount > 0;
                    bool useEnh = promotedRefineMode != HotEvalMode.DesperateRescue;
                    if (pCount >= 5 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        int midIdx = pCount / 2;
                        HotStepTrace snap = bestTrace;
                        if (RunSuffixJob(
                                in snap, pBounds[midIdx], midIdx + 1,
                                SolverSearchProfile.Wide(480, 200_000), promotedRefineMode,
                                allowAdditionalPaidPotions: allowPaidSuffix,
                                jobTag: $"promoted-T{midIdx + 1}-mid480",
                                enableEnhancedRetention: useEnh,
                                disableTurnBoundaryRollouts: true,
                                forceRelaxZeroPotion: promotedRelaxZeroPotion))
                        {
                            pCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, pBounds);
                            allowPaidSuffix = bestKey.OptionalPaidPotionCount > 0;
                        }
                    }
                    if (pCount >= 5 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        int midIdx = pCount / 2;
                        int earlierIdx = Math.Max(1, midIdx - 1);
                        HotStepTrace snap = bestTrace;
                        RunSuffixJob(
                            in snap, pBounds[earlierIdx], earlierIdx + 1,
                            SolverSearchProfile.Wide(480, 200_000), promotedRefineMode,
                            allowAdditionalPaidPotions: allowPaidSuffix,
                            jobTag: $"promoted-T{earlierIdx + 1}-roll480",
                            enableEnhancedRetention: useEnh,
                            disableTurnBoundaryRollouts: promotedRefineMode == HotEvalMode.DesperateRescue,
                            forceRelaxZeroPotion: promotedRelaxZeroPotion);
                    }
                    return;
                }

                Span<int> boundaries = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
                int boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                    rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);

                bool HasSubstantialUpside() => !CleanWin()
                    || bestKey.OptionalPaidPotionCount > 0
                    || (bestKey.ProjectedBattleHpLost - hotPolicy.BattleHpLostSoFar) >= 8
                    || bestKey.StrategicHpDeficit >= 8;

                int FindLatestPrePotionBoundary(in HotStepTrace trace, ReadOnlySpan<int> bnds, int count, int maxScan)
                {
                    int scanMax = Math.Min(count, maxScan);
                    for (int b = scanMax - 1; b >= 0; b--)
                    {
                        if (HotSuffixLns.TryReplayPrefixCheckpoint(
                                rootBundle, in hotPolicy, rootPotionCosts, in trace, bnds[b], b + 1,
                                out HotSuffixCheckpointSeed probeSeed)
                            && probeSeed.OptionalPaidPotionCount < bestKey.OptionalPaidPotionCount)
                        {
                            return b;
                        }
                    }
                    return -1;
                }

                if (suffixPhase == SuffixPhaseUnwonWinPolish)
                {
                    if (boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        RunSuffixJob(
                            in snapshot,
                            boundaries[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 200_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T1-bal480-enh",
                            enableEnhancedRetention: true);
                    }
                    return;
                }

                if (suffixPhase == SuffixPhaseEarlyPotionTrim)
                {
                    if (boundaryCount > 0 && bestKey.OptionalPaidPotionCount > 0 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        int latestPrePotionIdx = FindLatestPrePotionBoundary(in bestTrace, boundaries, boundaryCount, maxScan: 4);
                        if (latestPrePotionIdx >= 0)
                        {
                            HotStepTrace snapshot = bestTrace;
                            RunSuffixJob(
                                in snapshot,
                                boundaries[latestPrePotionIdx],
                                latestPrePotionIdx + 1,
                                SolverSearchProfile.Default with { BeamWidth = 320, MaxExpandedNodes = 180_000 },
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: false,
                                jobTag: $"primary-T{latestPrePotionIdx + 1}-noExtraPaid320",
                                enableEnhancedRetention: true);
                        }
                    }
                    return;
                }

                if (suffixPhase == SuffixPhaseBaseline)
                {
                    // Priority 1: If incumbent spent optional paid potion(s) after a clean T1..T4 boundary,
                    // run a focused no-additional-paid-potion suffix pass from the latest pre-potion boundary first.
                    if (boundaryCount > 0 && bestKey.OptionalPaidPotionCount > 0 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        int latestPrePotionIdx = FindLatestPrePotionBoundary(in bestTrace, boundaries, boundaryCount, maxScan: 4);
                        if (latestPrePotionIdx >= 0)
                        {
                            HotStepTrace snapshot = bestTrace;
                            RunSuffixJob(
                                in snapshot,
                                boundaries[latestPrePotionIdx],
                                latestPrePotionIdx + 1,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: false,
                                jobTag: $"primary-T{latestPrePotionIdx + 1}-noExtraPaid",
                                enableEnhancedRetention: true);

                            // Refresh boundaries if incumbent improved.
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    // Skip mathematically impossible allowPaid=true suffix jobs when incumbent already has
                    // 0 avoidable HP loss, 0 MaxHp loss, no growth/alchemize upside, and all strategy targets satisfied
                    // (only remaining upside is dropping the single optional paid potion).
                    // Priority 2: Primary incumbent T1-end full suffix refinement (legacy retention to preserve 100% of Wave 4D wins).
                    if (!HasZeroHpLossPaidOnlyUpside() && boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[0],
                                boundaryOrdinal: 1,
                                SolverSearchProfile.Wide(480, 220_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "primary-T1-bal480",
                                enableEnhancedRetention: false))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    // Priority 3: Primary incumbent T2-end full suffix refinement (legacy retention to preserve 100% of Wave 4D wins).
                    if (!HasZeroHpLossPaidOnlyUpside() && boundaryCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[1],
                                boundaryOrdinal: 2,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "primary-T2-bal480",
                                enableEnhancedRetention: false))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    // Priority 4: Optional secondary distinct-opening T1-end checkpoint when substantial upside remains.
                    // When incumbent already has 0 avoidable HP loss with 1 paid potion, defer secondary T1-noExtraPaid
                    // so full-tree StrictFewerPaid isolation runs before spending budget on a single secondary T1 prefix.
                    if (!HasZeroHpLossPaidOnlyUpside() && hasSecondaryTrace && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        Span<int> secBoundaries = stackalloc int[4];
                        int secCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in secondaryTrace, secBoundaries);
                        if (secCount >= 1)
                        {
                            HotStepTrace secSnapshot = secondaryTrace;
                            if (bestKey.OptionalPaidPotionCount > 0
                                && HotSuffixLns.TryReplayPrefixCheckpoint(
                                    rootBundle, in hotPolicy, rootPotionCosts, in secSnapshot, secBoundaries[0], 1,
                                    out HotSuffixCheckpointSeed secSeed)
                                && secSeed.OptionalPaidPotionCount < bestKey.OptionalPaidPotionCount)
                            {
                                RunSuffixJob(
                                    in secSnapshot,
                                    secBoundaries[0],
                                    boundaryOrdinal: 1,
                                    SolverSearchProfile.Wide(480, 180_000),
                                    HotEvalMode.Balanced,
                                    allowAdditionalPaidPotions: false,
                                    jobTag: "secondary-T1-noExtraPaid",
                                    enableEnhancedRetention: false);
                            }

                            if (!HasZeroHpLossPaidOnlyUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                            {
                                RunSuffixJob(
                                    in secSnapshot,
                                    secBoundaries[0],
                                    boundaryOrdinal: 1,
                                    SolverSearchProfile.Wide(480, 200_000),
                                    HotEvalMode.Balanced,
                                    allowAdditionalPaidPotions: true,
                                    jobTag: "secondary-T1-bal480",
                                    enableEnhancedRetention: false);
                            }
                        }
                    }

                    return;
                }

                if (suffixPhase == SuffixPhaseEnhanced)
                {
                    // Wave 6 Post-Wave5 Enhanced Suffix LNS: runs after W640 + Wave 5 Enhanced with a lean primary-anchor
                    // budget (noExtraPaid T1..T4 + primary T1..T3 bal480-enh) so baseline/W640/Wave5 AND W960+ widening
                    // are never starved; speculative multi-mode & alt/secondary-anchor enhanced jobs run in SuffixPhaseDeep.
                    if (boundaryCount > 0 && bestKey.OptionalPaidPotionCount > 0 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        int latestPrePotionIdx = FindLatestPrePotionBoundary(in bestTrace, boundaries, boundaryCount, maxScan: 4);
                        if (latestPrePotionIdx >= 0)
                        {
                            HotStepTrace snapshot = bestTrace;
                            RunSuffixJob(
                                in snapshot,
                                boundaries[latestPrePotionIdx],
                                latestPrePotionIdx + 1,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: false,
                                jobTag: $"primary-T{latestPrePotionIdx + 1}-noExtraPaid-enh",
                                enableEnhancedRetention: true);

                            if (bestTraceMode is HotEvalMode.SetupAndSurvival or HotEvalMode.Offense
                                && canContinuePortfolio() && HasSuffixLnsUpside())
                            {
                                RunSuffixJob(
                                    in snapshot,
                                    boundaries[latestPrePotionIdx],
                                    latestPrePotionIdx + 1,
                                    SolverSearchProfile.Wide(480, 160_000),
                                    bestTraceMode,
                                    allowAdditionalPaidPotions: false,
                                    jobTag: $"primary-T{latestPrePotionIdx + 1}-noExtraPaid-{bestTraceMode}-enh",
                                    enableEnhancedRetention: true);
                            }

                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    if (!HasZeroHpLossPaidOnlyUpside() && boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[0],
                                boundaryOrdinal: 1,
                                SolverSearchProfile.Wide(480, 200_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "primary-T1-bal480-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    if (!HasZeroHpLossPaidOnlyUpside() && boundaryCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[1],
                                boundaryOrdinal: 2,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "primary-T2-bal480-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    if (!HasZeroHpLossPaidOnlyUpside() && boundaryCount >= 3 && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[2],
                                boundaryOrdinal: 3,
                                SolverSearchProfile.Wide(480, 160_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "primary-T3-bal480-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    return;
                }

                // Deep phase (budget-independent, scheduled after W960+): mid-route endgame, SetupAndSurvival, W640,
                // T4, mode-matched T1..T3, and alternative/secondary anchor suffix passes.
                if (HasZeroHpLossPaidOnlyUpside())
                    return;
                bool deepEnhanced = CleanWin();
                // Priority 5: Mid-route endgame refinement on long routes (>= 5 turn boundaries).
                if (boundaryCount >= 5 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    int midIdx = boundaryCount / 2;
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[midIdx],
                            boundaryOrdinal: midIdx + 1,
                            SolverSearchProfile.Wide(480, 200_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: $"primary-T{midIdx + 1}-mid480",
                            enableEnhancedRetention: deepEnhanced))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                // Priority 6: T1-end SetupAndSurvival + wide W640 refinement (runs first on W960-discovered openings).
                if (boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 220_000),
                            HotEvalMode.SetupAndSurvival,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T1-setup480",
                            enableEnhancedRetention: deepEnhanced))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                if (boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(640, 320_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T1-bal640",
                            enableEnhancedRetention: deepEnhanced))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                if (!deepEnhanced)
                    return;

                if (boundaryCount >= 4 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[3],
                            boundaryOrdinal: 4,
                            SolverSearchProfile.Wide(480, 180_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T4-bal480-enh",
                            enableEnhancedRetention: true))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                // Mode-matched / SetupAndSurvival suffix passes on T1..T3 when substantial upside remains.
                if (HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotEvalMode altMode = bestTraceMode == HotEvalMode.Offense
                        ? HotEvalMode.Offense
                        : HotEvalMode.SetupAndSurvival;
                    string altTag = altMode == HotEvalMode.Offense ? "off480" : "setup480";

                    if (boundaryCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[0],
                                boundaryOrdinal: 1,
                                SolverSearchProfile.Wide(480, 180_000),
                                altMode,
                                allowAdditionalPaidPotions: true,
                                jobTag: $"primary-T1-{altTag}-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    if (boundaryCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[1],
                                boundaryOrdinal: 2,
                                SolverSearchProfile.Wide(480, 160_000),
                                altMode,
                                allowAdditionalPaidPotions: true,
                                jobTag: $"primary-T2-{altTag}-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }

                    if (boundaryCount >= 3 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        HotStepTrace snapshot = bestTrace;
                        if (RunSuffixJob(
                                in snapshot,
                                boundaries[2],
                                boundaryOrdinal: 3,
                                SolverSearchProfile.Wide(480, 140_000),
                                altMode,
                                allowAdditionalPaidPotions: true,
                                jobTag: $"primary-T3-{altTag}-enh",
                                enableEnhancedRetention: true))
                        {
                            boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                                rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                        }
                    }
                }

                // Distinct winning alternative anchor (divergent at T1 or T2) across T1..T3.
                if (hasAltWinTrace && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    Span<int> altBoundaries = stackalloc int[4];
                    HotStepTrace altSnapshot = altWinTrace;
                    int altCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in altSnapshot, altBoundaries);
                    if (altCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in altSnapshot,
                            altBoundaries[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(480, 180_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "altwin-T1-bal480-enh",
                            enableEnhancedRetention: true);
                    }
                    if (altCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in altSnapshot,
                            altBoundaries[1],
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(480, 160_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "altwin-T2-bal480-enh",
                            enableEnhancedRetention: true);
                    }
                    if (altCount >= 3 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in altSnapshot,
                            altBoundaries[2],
                            boundaryOrdinal: 3,
                            SolverSearchProfile.Wide(480, 140_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "altwin-T3-bal480-enh",
                            enableEnhancedRetention: true);
                    }
                }

                // Secondary distinct-opening enhanced T1/T2 refinement.
                if (hasSecondaryTrace && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    Span<int> secBoundaries = stackalloc int[4];
                    HotStepTrace secSnapshot = secondaryTrace;
                    int secCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in secSnapshot, secBoundaries);
                    if (secCount >= 1)
                    {
                        if (bestKey.OptionalPaidPotionCount > 0
                            && HotSuffixLns.TryReplayPrefixCheckpoint(
                                rootBundle, in hotPolicy, rootPotionCosts, in secSnapshot, secBoundaries[0], 1,
                                out HotSuffixCheckpointSeed secSeed)
                            && secSeed.OptionalPaidPotionCount < bestKey.OptionalPaidPotionCount)
                        {
                            RunSuffixJob(
                                in secSnapshot,
                                secBoundaries[0],
                                boundaryOrdinal: 1,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: false,
                                jobTag: "secondary-T1-noExtraPaid-enh",
                                enableEnhancedRetention: true);
                        }

                        if (canContinuePortfolio() && HasSuffixLnsUpside())
                        {
                            RunSuffixJob(
                                in secSnapshot,
                                secBoundaries[0],
                                boundaryOrdinal: 1,
                                SolverSearchProfile.Wide(480, 180_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "secondary-T1-bal480-enh",
                                enableEnhancedRetention: true);
                        }

                        if (secCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                        {
                            RunSuffixJob(
                                in secSnapshot,
                                secBoundaries[1],
                                boundaryOrdinal: 2,
                                SolverSearchProfile.Wide(480, 160_000),
                                HotEvalMode.Balanced,
                                allowAdditionalPaidPotions: true,
                                jobTag: "secondary-T2-bal480-enh",
                                enableEnhancedRetention: true);
                        }
                    }
                }

                // Priority 7 (CleanWin deep): Wide W640 T2/T3 + Setup640 + AltWin640 refinement.
                if (boundaryCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[1],
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(640, 260_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T2-bal640-enh",
                            enableEnhancedRetention: true))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                if (boundaryCount >= 3 && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[2],
                            boundaryOrdinal: 3,
                            SolverSearchProfile.Wide(640, 220_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T3-bal640-enh",
                            enableEnhancedRetention: true))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                if (HasSubstantialUpside() && boundaryCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    HotStepTrace snapshot = bestTrace;
                    if (RunSuffixJob(
                            in snapshot,
                            boundaries[1],
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(640, 220_000),
                            HotEvalMode.SetupAndSurvival,
                            allowAdditionalPaidPotions: true,
                            jobTag: "primary-T2-setup640-enh",
                            enableEnhancedRetention: true))
                    {
                        boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                            rootBundle, in hotPolicy, rootPotionCosts, in bestTrace, boundaries);
                    }
                }

                if (hasAltWinTrace && HasSubstantialUpside() && canContinuePortfolio() && HasSuffixLnsUpside())
                {
                    Span<int> altBoundaries = stackalloc int[4];
                    HotStepTrace altSnapshot = altWinTrace;
                    int altCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(
                        rootBundle, in hotPolicy, rootPotionCosts, in altSnapshot, altBoundaries);
                    if (altCount >= 1 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in altSnapshot,
                            altBoundaries[0],
                            boundaryOrdinal: 1,
                            SolverSearchProfile.Wide(640, 240_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "altwin-T1-bal640-enh",
                            enableEnhancedRetention: true);
                    }
                    if (altCount >= 2 && canContinuePortfolio() && HasSuffixLnsUpside())
                    {
                        RunSuffixJob(
                            in altSnapshot,
                            altBoundaries[1],
                            boundaryOrdinal: 2,
                            SolverSearchProfile.Wide(640, 200_000),
                            HotEvalMode.Balanced,
                            allowAdditionalPaidPotions: true,
                            jobTag: "altwin-T2-bal640-enh",
                            enableEnhancedRetention: true);
                    }
                }
            }

            void RunPortfolio()
            {
                stage = 4;
                bool CanContinuePortfolio() => CanContinue()
                    && (policy.PortfolioMaxTotalExpandedNodes is not { } nodeCap || totalExpanded < nodeCap);
                bool CanContinueWidening() => CanContinuePortfolio()
                    && !HasCleanZeroLossPortfolioWin(bestPass.HasVictory, in bestKey, in hotPolicy);
                if (!CanContinueWidening()) return;
                if (CleanWin()
                    && hasBaselineKey
                    && bestKey.OptionalPaidPotionCount >= 2
                    && hotPolicy.EncounterBossHpRelief != BossHpRelief.RunEnding
                    && CanContinueWidening())
                {
                    // When 0-potion already proved the fight is winnable (hasBaselineKey), yet the current
                    // incumbent still spent >= 2 paid potions, run a single fast noExtraPaid suffix trim
                    // before Balanced W480 so heavy fights don't time out before attempting potion reduction.
                    RunSuffixLns(CanContinueWidening, SuffixPhaseEarlyPotionTrim);
                    if (!CanContinueWidening()) return;
                }
                bool ranPrimarySuffixLns = false;
                bool ranEnhancedSuffixLns = false;
                bool ranDeepSuffixLns = false;
                bool ranWave5Bal320 = false;
                bool ranWave5Bal480 = false;
                bool ranWave5Setup480 = false;
                bool ranWave5Bal640 = false;
                bool ranEarlyZeroRolloutW640 = false;
                bool balanced480Won;

                // Adaptive choice-bound escalation: when Stages 1-3 (pile<=18, hand<=24) still have no clean
                // win, 0 rollout victories across evaluated candidates, and >= 3.5M choice branches explored,
                // immediately run a wider-choice-cap (pile=36, hand=48) pure-evaluator W640 Balanced pass
                // before narrow-choice-cap W240/W480 rollout passes can starve it out of a 15s budget.
                if (!CleanWin()
                    && !rootHasWaterfallGiant
                    && totalRolloutStats.RolloutCandidates > 0
                    && totalRolloutStats.RolloutVictoriesFound == 0
                    && totalChoices >= 3_500_000L
                    && PortfolioModeAvailable(HotEvalMode.Balanced)
                    && CanContinueWidening())
                {
                    ranEarlyZeroRolloutW640 = true;
                    RunPortfolioMember(
                        SolverSearchProfile.Wide(640, 520_000),
                        HotEvalMode.Balanced,
                        enableEnhancedRetention: false,
                        disableTurnBoundaryRollouts: true);
                    if (!CanContinueWidening()) return;
                }

                if (!CleanWin() && !rootHasWaterfallGiant)
                {
                    // On unwon non-WaterfallGiant fights, run SetupAndSurvival W480 before Balanced W480 so
                    // long-horizon scaling bosses (e.g. Knowledge Demon) complete their setup-focused W480 pass
                    // well inside tight budgets; already-won fights and Waterfall Giant keep Balanced W480 first.
                    RunPortfolioMember(SolverSearchProfile.Wide(480, 240_000), HotEvalMode.SetupAndSurvival);
                    if (!CanContinueWidening()) return;
                    if (CleanWin() && CanContinueWidening())
                    {
                        // SetupAndSurvival W480 just flipped an unwon fight to a clean win: polish its T1
                        // suffix with enhanced retention right away while budget remains before Balanced W480
                        // (without suppressing SuffixPhaseEnhanced later; suffixExecutedJobs deduplicates it).
                        RunSuffixLns(CanContinueWidening, SuffixPhaseUnwonWinPolish);
                        if (!CanContinueWidening()) return;
                    }
                    HotPassOutcome bal480Pass = RunPortfolioMember(SolverSearchProfile.Wide(480, 360_000), HotEvalMode.Balanced);
                    balanced480Won = bal480Pass.HasVictory;
                    if (!CanContinueWidening()) return;
                }
                else
                {
                    if (stage3SkippedHopelessZero
                        && PortfolioModeAvailable(HotEvalMode.Balanced)
                        && CanContinueWidening())
                    {
                        // When Stage 3 was skipped because 0-pot is >= 35V behind the paid win, go straight into
                        // Wave 5 Enhanced Balanced W640 first so deep scaling paid-potion boss fights reach W640
                        // structural retention inside tight 15s budgets before legacy W480.
                        ranWave5Bal640 = true;
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(640, 520_000),
                            HotEvalMode.Balanced,
                            enableEnhancedRetention: true);
                        if (!CanContinueWidening()) return;
                    }
                    HotPassOutcome bal480Pass = RunPortfolioMember(
                        SolverSearchProfile.Wide(480, 360_000),
                        HotEvalMode.Balanced);
                    balanced480Won = bal480Pass.HasVictory;
                    if (!CanContinueWidening()) return;
                    if (rootHasWaterfallGiant && !CleanWin() && PortfolioModeAvailable(HotEvalMode.Offense))
                    {
                        // Deep narrow Steam-Race pass after Balanced W480 (0 impact on fights that already won cleanly):
                        // W192 / 220k reaches Turn 24-42 within ~2s instead of stalling at Turn 8-12 on W480.
                        RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 192, MaxExpandedNodes = 220_000 },
                            HotEvalMode.Offense,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            enableStructuralDedup: true);
                        if (!CanContinueWidening()) return;
                    }
                    if (rootHasWaterfallGiant && !CleanWin() && PortfolioModeAvailable(HotEvalMode.DesperateRescue))
                    {
                        RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 192, MaxExpandedNodes = 180_000 },
                            HotEvalMode.DesperateRescue,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            enableStructuralDedup: true);
                        if (!CanContinueWidening()) return;
                    }
                    RunPortfolioMember(SolverSearchProfile.Wide(480, 240_000), HotEvalMode.SetupAndSurvival);
                    if (!CanContinueWidening()) return;
                }
                if (BossTempoEligible() && CanContinueWidening())
                {
                    if (rootHasWaterfallGiant && !CleanWin())
                    {
                        if (PortfolioModeAvailable(HotEvalMode.Offense))
                        {
                            RunPortfolioMember(SolverSearchProfile.Wide(400, 240_000),
                                HotEvalMode.Offense,
                                paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                                enableStructuralDedup: true);
                        }
                    }
                    else
                    {
                        RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 320, MaxExpandedNodes = 160_000 },
                            HotEvalMode.Offense);
                    }
                }
                if (!CanContinueWidening()) return;

                // When Balanced W480 could not even win a high-strategic-loss Boss fight (only Offense rescued a win
                // with >= 15 strategic HP deficit after boss HP relief), immediately run a fast no-rollout
                // DesperateRescue W480 pass before Suffix LNS spends budget refining Balanced-mode suffixes.
                if (CleanWin()
                    && !balanced480Won
                    && hotPolicy.IsBossEncounter
                    && bestKey.StrategicHpDeficit >= 15
                    && PortfolioModeAvailable(HotEvalMode.DesperateRescue)
                    && CanContinueWidening())
                {
                    HotRouteKey beforeRescueKey = bestKey;
                    RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 480, MaxExpandedNodes = 360_000 },
                        HotEvalMode.DesperateRescue,
                        disableTurnBoundaryRollouts: true,
                        forceRelaxZeroPotion: bestKey.OptionalPaidPotionCount > 0);
                    if (bestKey != beforeRescueKey && CanContinueWidening())
                    {
                        RunSuffixLns(
                            CanContinueWidening,
                            SuffixPhasePromotedNoRolloutRefine,
                            promotedRefineMode: HotEvalMode.DesperateRescue,
                            promotedRelaxZeroPotion: bestKey.OptionalPaidPotionCount > 0);
                    }
                    if (!CanContinueWidening())
                        return;

                    // On non-WaterfallGiant high-strategic-loss bosses where Balanced W480 could not win,
                    // refine the DesperateRescue/Offense opening across early-mid boundaries (T2..T6)
                    // before Stage 4 returns to Balanced suffix/widening passes.
                    if (!rootHasWaterfallGiant && bestKey.StrategicHpDeficit >= 15 && CanContinueWidening())
                    {
                        RunSuffixLns(
                            CanContinueWidening,
                            SuffixPhaseHighDeficitBossRefine,
                            promotedRefineMode: bestTraceMode is HotEvalMode.Offense or HotEvalMode.DesperateRescue
                                ? bestTraceMode
                                : HotEvalMode.DesperateRescue,
                            promotedRelaxZeroPotion: bestKey.OptionalPaidPotionCount > 0);
                        if (!CanContinueWidening())
                            return;
                    }
                }

                // Wave 4D Phase 1 (Checkpoint Re-Rooting / Suffix LNS):
                // When W480 already established a clean victory with remaining economic upside (!HasCleanZeroLossPortfolioWin),
                // refine T1/T2 suffixes before W640 Balanced (zero wall-clock / budget branching for strict prefix monotonicity)
                // so heavy post-victory fights such as PB-089 receive suffix refinement before W640 can exhaust budget.
                // Unresolved fights (!CleanWin) skip Phase 1 here so W640, 4A rescue & W960+ widening keep 100% of their budget.
                if (CleanWin() && CanContinueWidening())
                {
                    // Generic multi-potion / heterogeneous-cost potion tightening (zero case-ID hardcoding):
                    // When the winning incumbent spent >= 2 paid potions, run fewer-potion & cheapest-potion-tier
                    // passes BEFORE SuffixPhaseBaseline so SuffixLns refines the reduced-potion route instead of
                    // spending budget refining a dominated T1 expensive-potion prefix.
                    bool ranCheapestTierTightening = false;
                    void RunCheapestSinglePotionPass()
                    {
                        if (ranCheapestTierTightening
                            || !PortfolioAllowsPaid()
                            || bestKey.OptionalPaidPotionCount < 1
                            || hotPolicy.EncounterBossHpRelief == BossHpRelief.RunEnding
                            || !PortfolioModeAvailable(HotEvalMode.Balanced)
                            || !CanContinueWidening())
                        {
                            return;
                        }

                        int minRootPaidCost = int.MaxValue;
                        int maxUsedPaidCost = 0;
                        int slotCount = Math.Min((int)rootState.PotionSlotCount, HotLimits.MaxPotions);
                        for (int slot = 0; slot < slotCount; slot++)
                        {
                            ushort slotBit = (ushort)(1 << slot);
                            if ((hotPolicy.PaidOptionalSlotMask & slotBit) == 0)
                                continue;
                            int c = (uint)slot < (uint)rootPotionCosts.Length && rootPotionCosts[slot] > 0
                                ? rootPotionCosts[slot]
                                : 0;
                            if (c <= 0)
                                continue;
                            if (c < minRootPaidCost)
                                minRootPaidCost = c;
                            if ((bestKey.PotionMask & slotBit) != 0 && c > maxUsedPaidCost)
                                maxUsedPaidCost = c;
                        }

                        if (minRootPaidCost < maxUsedPaidCost)
                        {
                            ranCheapestTierTightening = true;
                            RunPortfolioMember(
                                SolverSearchProfile.Wide(480, 240_000),
                                HotEvalMode.Balanced,
                                enableEnhancedRetention: true,
                                maxOptionalPaidPotions: 1,
                                maxOptionalPotionStrategicCost: minRootPaidCost);
                        }
                    }

                    if (PortfolioAllowsPaid()
                        && bestKey.OptionalPaidPotionCount >= 2
                        && hotPolicy.EncounterBossHpRelief != BossHpRelief.RunEnding
                        && PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        int startPaidCount = bestKey.OptionalPaidPotionCount;
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 240_000),
                            HotEvalMode.Balanced,
                            enableEnhancedRetention: true,
                            maxOptionalPaidPotions: 1,
                            maxOptionalPotionStrategicCost: Math.Max(0, bestKey.OptionalPotionStrategicCost - 1));
                        if (!CanContinueWidening())
                            return;

                        if (startPaidCount >= 3 && bestKey.OptionalPaidPotionCount >= 3)
                        {
                            RunPortfolioMember(
                                SolverSearchProfile.Wide(480, 240_000),
                                HotEvalMode.Balanced,
                                enableEnhancedRetention: true,
                                maxOptionalPaidPotions: startPaidCount - 1,
                                maxOptionalPotionStrategicCost: Math.Max(0, bestKey.OptionalPotionStrategicCost - 1));
                            if (!CanContinueWidening())
                                return;
                        }
                    }

                    RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                    ranPrimarySuffixLns = true;
                    if (!CanContinueWidening())
                        return;

                    RunCheapestSinglePotionPass();
                    if (!CanContinueWidening())
                        return;
                }
                else if (!CleanWin() && CanContinueWidening() && PortfolioModeAvailable(HotEvalMode.Balanced))
                {
                    // When all Stage 1-4 rollout evaluations so far found 0 wins and we still have no clean win,
                    // run a pure evaluator-guided W640 Balanced pass (disableTurnBoundaryRollouts: true) before
                    // Wave5/W640 rollout passes so choice-heavy curse/infested fights get an unbiased wide pass
                    // inside 15s (zero cost to fights with rollout wins or prior clean wins).
                    if (!ranEarlyZeroRolloutW640 && totalRolloutStats.RolloutCandidates > 0 && totalRolloutStats.RolloutVictoriesFound == 0)
                    {
                        ranEarlyZeroRolloutW640 = true;
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(640, 520_000),
                            HotEvalMode.Balanced,
                            enableEnhancedRetention: false,
                            disableTurnBoundaryRollouts: true);
                        if (!CanContinueWidening())
                            return;
                        if (CleanWin())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                            ranPrimarySuffixLns = true;
                            if (!CanContinueWidening())
                                return;
                        }
                    }

                    // Early unwon Wave 5 Enhanced probe (zero cost to already-won fights):
                    // Unlocks two-level structural SigCap + turn-aware Floor+Merit buckets at W480 before W640/4A
                    // can exhaust 15s budget on long unwon boss fights (e.g. Waterfall Giant).
                    if (!CleanWin() && CanContinueWidening())
                    {
                        ranWave5Bal480 = true;
                        RunPortfolioMember(SolverSearchProfile.Wide(480, 360_000),
                            HotEvalMode.Balanced, enableEnhancedRetention: true);
                        if (!CanContinueWidening())
                            return;
                    }
                }

                bool priorPaidUse = HasPriorPaidUse(battleDamage.PotionIdsUsedSoFar, rootBundle.Rules);
                bool canRunUnpaidIsolation = BasePortfolioAllowsPaid()
                    && hotPolicy.PaidOptionalPotionCount > 0
                    && hotPolicy.ConfiguredPotionPolicy != SolverPotionPolicy.RequireAtLeastOne
                    && hotPolicy.ForcedPotionSlotMask == 0
                    && !priorPaidUse
                    && !zeroPaidProvenDead;

                // When W480 already achieved a 0-avoidable-HP-loss 1-paid-potion win, the primary remaining
                // economic upside is finding a 0-paid-potion victory. Run a fast no-rollout enhanced 0-paid
                // pass before W640 Balanced so heavy fights do not time out in paid-bucket W640 before isolating
                // the unpaid frontier.
                if (HasZeroHpLossPaidOnlyUpside()
                    && canRunUnpaidIsolation
                    && PortfolioModeAvailable(HotEvalMode.Balanced)
                    && CanContinueWidening())
                {
                    HotRouteKey beforeZeroKey = bestKey;
                    RunPortfolioMember(SolverSearchProfile.Wide(640, 520_000),
                        HotEvalMode.Balanced,
                        zeroPaid: true,
                        enableEnhancedRetention: true,
                        disableTurnBoundaryRollouts: true);
                    if (bestKey != beforeZeroKey && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhasePromotedNoRolloutRefine);
                        if (!CanContinueWidening())
                            return;
                    }
                }

                if (CanContinueWidening() && PortfolioModeAvailable(HotEvalMode.BaseScoreOnly))
                {
                    RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 240, MaxExpandedNodes = 100_000 },
                        HotEvalMode.BaseScoreOnly);
                    if (!CanContinueWidening())
                        return;
                }

                HotRouteKey preW640Key = bestKey;
                bool preW640Won = bestPass.HasVictory;
                SolverSearchProfile balanced = SolverSearchProfile.Wide(640, 520_000);
                SolverSearchProfile? nextBalanced = null;
                if (PortfolioModeAvailable(HotEvalMode.Balanced))
                {
                    HotPassOutcome balancedPass = RunPortfolioMember(balanced, HotEvalMode.Balanced);
                    nextBalanced = WidenAfter(
                        balanced,
                        in balancedPass,
                        portfolioWidthCeiling,
                        KeepEarlyBeamWidth(balancedPass.HasVictory, in bestKey, in hotPolicy),
                        memberNodeCeiling: ResolveActiveMemberNodeCeiling(),
                        allowHorizonWiden: detMode && policy.DeterministicWidenUnwonOnHorizonStop && (!bestPass.HasVictory || !bestKey.Survives),
                        deterministicMode: detMode);
                }
                if (!CanContinueWidening())
                    return;

                // If W640 Balanced discovered the first clean win or improved the incumbent, refine the new trace
                // (suffixExecutedJobs skips any checkpoint already explored before W640).
                if (CleanWin() && (!ranPrimarySuffixLns || !preW640Won || bestKey != preW640Key))
                {
                    RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                    ranPrimarySuffixLns = true;
                    if (!CanContinueWidening())
                        return;
                }

                // Dedicated no-win rescue passes after W640 Balanced (zero impact on fights that already won cleanly through W640):
                // 1) Relaxed-potion rescue when paid optional potions exist (rescues Turn-1 multi-potion fights such as PB-086);
                // 2) Structurally-deduped W640 Balanced rescue if still without a clean win (rescues permutation-bound fights such as M1X-24).
                if (!CleanWin() && PortfolioAllowsPaid() && hotPolicy.PaidOptionalPotionCount > 0
                    && PortfolioModeAvailable(HotEvalMode.Balanced))
                {
                    RunPortfolioMember(balanced, HotEvalMode.Balanced, paidPhaseOverride: true, enableStructuralDedup: false);
                    if (!CanContinueWidening())
                        return;
                }
                if (!CleanWin() && PortfolioModeAvailable(HotEvalMode.Balanced))
                {
                    RunPortfolioMember(balanced, HotEvalMode.Balanced,
                        paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                        enableStructuralDedup: true);
                    if (!CanContinueWidening())
                        return;
                }

                // Dedicated no-rollout rescue passes when still without a clean win after W640 + rescues
                // (zero cost to fights that already won cleanly): pure evaluator-guided Offense / DesperateRescue /
                // Balanced passes recover lines misled by zero-win turn-boundary rollouts (e.g. Infested / Curse bosses).
                if (!CleanWin() && CanContinueWidening())
                {
                    if (!zeroPaidProvenDead && PortfolioModeAvailable(HotEvalMode.Offense))
                    {
                        RunPortfolioMember(
                            SolverSearchProfile.Default with { BeamWidth = 320, MaxExpandedNodes = 240_000 },
                            HotEvalMode.Offense,
                            zeroPaid: true,
                            disableTurnBoundaryRollouts: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!CleanWin() && PortfolioModeAvailable(HotEvalMode.Offense))
                    {
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 320_000),
                            HotEvalMode.Offense,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            disableTurnBoundaryRollouts: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!CleanWin() && PortfolioModeAvailable(HotEvalMode.DesperateRescue))
                    {
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 320_000),
                            HotEvalMode.DesperateRescue,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            disableTurnBoundaryRollouts: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!CleanWin() && !ranEarlyZeroRolloutW640 && PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        RunPortfolioMember(
                            balanced,
                            HotEvalMode.Balanced,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            disableTurnBoundaryRollouts: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (CleanWin() && !ranPrimarySuffixLns && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                        ranPrimarySuffixLns = true;
                        if (!CanContinueWidening())
                            return;
                    }
                }

                // Isolated Stage-4 RunEnding non-lethal HP relief pass (zero interference with Stage 1-3, W480,
                // W640, or post-W640 rescues): discounts non-lethal ongoing HP/threat to 30% while keeping lethal
                // survival guards 100% intact, unlocking final-boss trade-HP-for-setup/tempo wins.
                if (hotPolicy.StrategicBossHpRelief == BossHpRelief.RunEnding
                    && CanContinueWidening()
                    && (!CleanWin()
                        || bestKey.OptionalPaidPotionCount > 0
                        || (bestKey.ProjectedBattleHpLost - hotPolicy.BattleHpLostSoFar) > 0))
                {
                    HotRouteKey preRunEndingKey = bestKey;
                    bool preRunEndingWon = bestPass.HasVictory;
                    if (PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 320_000),
                            HotEvalMode.Balanced,
                            paidPhaseOverride: !CleanWin() && hotPolicy.PaidOptionalPotionCount > 0,
                            enableEnhancedRetention: true,
                            relaxRunEndingOngoingHp: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!CleanWin() && PortfolioModeAvailable(HotEvalMode.SetupAndSurvival))
                    {
                        RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 240_000),
                            HotEvalMode.SetupAndSurvival,
                            paidPhaseOverride: hotPolicy.PaidOptionalPotionCount > 0,
                            enableEnhancedRetention: true,
                            relaxRunEndingOngoingHp: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (CleanWin() && (!preRunEndingWon || bestKey != preRunEndingKey) && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                        ranPrimarySuffixLns = true;
                        if (!CanContinueWidening())
                            return;
                    }
                }

                bool ranTabuT1Opening = false;
                bool ranDelayedPotion = false;

                // Wave 5 Structural SigCap (two-level coarse/fine + EnemyDistSig/DeckStructSig) &
                // Turn-Aware Floor+Merit potion bucketing passes:
                // - Guarded by !HasCleanZeroLossPortfolioWin (via CanContinueWidening) and zero wall-clock branching
                //   for strict prefix monotonicity across 15s/30s/60s/180s/600s budgets.
                // - Each sub-pass tracks completion individually so early unwon probes never duplicate work.
                bool ranWave5Enhanced = false;
                void RunWave5Enhanced()
                {
                    ranWave5Enhanced = true;
                    if (!CanContinueWidening())
                        return;
                    if (!HasZeroHpLossPaidOnlyUpside() && !ranWave5Bal320 && !ranWave5Bal480 && PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        ranWave5Bal320 = true;
                        RunPortfolioMember(SolverSearchProfile.Default with { BeamWidth = 320, MaxExpandedNodes = 240_000 },
                            HotEvalMode.Balanced, enableEnhancedRetention: true);
                    }
                    if (!CanContinueWidening())
                        return;
                    // Structural ExtraTurn T1 opening isolation (e.g. Pael's Eye / Vault):
                    // dedicate 100% suffix beam width to the T1 extra-turn branch (0 ms on fights without T1 extra turn).
                    if (CleanWin() && hasExtraTurnT1Trace && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhaseExtraTurnT1);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!HasZeroHpLossPaidOnlyUpside() && !ranWave5Setup480 && PortfolioModeAvailable(HotEvalMode.SetupAndSurvival))
                    {
                        ranWave5Setup480 = true;
                        RunPortfolioMember(SolverSearchProfile.Wide(480, 240_000),
                            HotEvalMode.SetupAndSurvival, enableEnhancedRetention: true);
                    }
                    if (!CanContinueWidening())
                        return;
                    // Orthogonal Tabu-T1 & Delayed-Potion specializations run ahead of Wave5 Bal640 so heavy
                    // multi-turn fights break T1 local-optimum monopolies before Bal640 exhausts a 15s budget.
                    if (!HasZeroHpLossPaidOnlyUpside())
                        RunStage4OrthogonalSpecializations();
                    if (!CanContinueWidening())
                        return;
                    if (!HasZeroHpLossPaidOnlyUpside() && !ranWave5Bal640 && PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        ranWave5Bal640 = true;
                        RunPortfolioMember(SolverSearchProfile.Wide(640, 520_000),
                            HotEvalMode.Balanced, enableEnhancedRetention: true);
                    }
                }

                void RunStage4OrthogonalSpecializations()
                {
                    if (!CleanWin() || !CanContinueWidening())
                        return;

                    // 1) Orthogonal Tabu-T1 Opening Pass: break T1/T2 local-optimum monopoly (e.g. T1 Power/Choice/Potion
                    //    dominance) by excluding the incumbent's T1 macro-opening at the Turn-1 boundary so 100% of a
                    //    W480 enhanced beam explores genuinely distinct T1 openings, followed by chained Tabu suffix refinement.
                    //    When incumbent already won with 0 paid potions, run 100% zero-paid width so paid buckets never starve
                    //    0-potion orthogonal T1 openings (e.g. T1 Colossus vs T1 Unmovable).
                    int avoidableHpLost = bestKey.ProjectedBattleHpLost - hotPolicy.BattleHpLostSoFar;
                    if (!ranTabuT1Opening
                        && (avoidableHpLost >= 4 || bestKey.OptionalPaidPotionCount > 0)
                        && bestKey.CombatEndedTurn >= hotPolicy.StartTurnNumber + 3
                        && PortfolioModeAvailable(HotEvalMode.Balanced)
                        && HotSuffixLns.TryBuildTurn1TabuFilter(rootBundle, in hotPolicy, in evalLookup, rootPotionCosts, in bestTrace, out HotTurn1TabuFilter t1Tabu))
                    {
                        ranTabuT1Opening = true;
                        HotRouteKey beforeTabuKey = bestKey;
                        bool tabuZeroPaid = bestKey.OptionalPaidPotionCount == 0 && canRunUnpaidIsolation;
                        int tabuMaxPaid = !tabuZeroPaid && bestKey.OptionalPaidPotionCount > 0
                            ? bestKey.OptionalPaidPotionCount
                            : -1;
                        int tabuMinPotTurn = !tabuZeroPaid && bestFirstTurnPotions > 0
                            ? hotPolicy.StartTurnNumber + 1
                            : 0;
                        HotPassOutcome tabuPass = RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 260_000),
                            HotEvalMode.Balanced,
                            zeroPaid: tabuZeroPaid,
                            enableEnhancedRetention: true,
                            disableTurnBoundaryRollouts: true,
                            maxOptionalPaidPotions: tabuMaxPaid,
                            minPaidPotionTurn: tabuMinPotTurn,
                            turn1Tabu: t1Tabu);

                        bool tabuImproved = bestKey != beforeTabuKey;
                        hasTabuWinTrace = false;
                        tabuWinAllowPaidSuffix = !tabuZeroPaid;
                        if (tabuPass.HasVictory && tabuPass.BestNodeId >= 0)
                        {
                            HotStepTrace extractedTabu = tabuImproved
                                ? bestTrace
                                : HotStepTrace.ExtractFromArena(nodeArena, tabuPass.BestNodeId, hotPolicy.StartTurnNumber);
                            if (!extractedTabu.IsEmpty)
                            {
                                tabuWinTrace = extractedTabu;
                                hasTabuWinTrace = true;
                            }
                        }

                        if (hasTabuWinTrace && CanContinueWidening())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseTabuRefine);
                        }
                        if (!CanContinueWidening())
                            return;
                    }

                    // 2) Delayed-Potion Tempo + Suffix Pass: when a multi-turn incumbent spent its paid potion on T1,
                    //    explore delayed-potion Offense trajectories (avoiding early turtle pruning) and immediately
                    //    refine from the potion-unlock boundary via Balanced enhanced Suffix LNS.
                    if (!ranDelayedPotion
                        && CleanWin()
                        && PortfolioAllowsPaid()
                        && bestKey.OptionalPaidPotionCount > 0
                        && bestFirstTurnPotions > 0
                        && bestKey.CombatEndedTurn >= hotPolicy.StartTurnNumber + 3
                        && PortfolioModeAvailable(HotEvalMode.Offense)
                        && CanContinueWidening())
                    {
                        ranDelayedPotion = true;
                        int delayedTurn = hotPolicy.StartTurnNumber
                            + Math.Clamp((bestKey.CombatEndedTurn - hotPolicy.StartTurnNumber + 2) / 3, 1, 3);
                        HotRouteKey beforeDelayedKey = bestKey;
                        HotPassOutcome delayedPass = RunPortfolioMember(
                            SolverSearchProfile.Wide(480, 320_000),
                            HotEvalMode.Offense,
                            enableEnhancedRetention: true,
                            minPaidPotionTurn: delayedTurn);

                        bool delayedImproved = bestKey != beforeDelayedKey;
                        hasDelayedWinTrace = false;
                        delayedWinMinPotTurn = delayedTurn;
                        if (delayedPass.HasVictory && delayedPass.BestNodeId >= 0)
                        {
                            HotStepTrace extractedDelayed = delayedImproved
                                ? bestTrace
                                : HotStepTrace.ExtractFromArena(nodeArena, delayedPass.BestNodeId, hotPolicy.StartTurnNumber);
                            if (!extractedDelayed.IsEmpty)
                            {
                                delayedWinTrace = extractedDelayed;
                                hasDelayedWinTrace = true;
                            }
                        }

                        if (hasDelayedWinTrace && CanContinueWidening())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseDelayedRefine);
                        }
                        if (!CanContinueWidening())
                            return;

                        if (bestKey.OptionalPaidPotionCount >= 2 && PortfolioModeAvailable(HotEvalMode.Balanced) && CanContinueWidening())
                        {
                            int fewerCap = bestKey.OptionalPaidPotionCount - 1;
                            RunPortfolioMember(
                                SolverSearchProfile.Wide(480, 360_000),
                                HotEvalMode.Balanced,
                                zeroPaid: fewerCap == 0,
                                enableEnhancedRetention: true,
                                maxOptionalPaidPotions: fewerCap,
                                disableTurnBoundaryRollouts: true);
                            if (!CanContinueWidening())
                                return;
                        }
                    }
                }

                if (!CleanWin() && CanContinueWidening())
                {
                    if (!ranWave5Bal640 && PortfolioModeAvailable(HotEvalMode.Balanced))
                    {
                        ranWave5Bal640 = true;
                        RunPortfolioMember(SolverSearchProfile.Wide(640, 520_000),
                            HotEvalMode.Balanced, enableEnhancedRetention: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (!CleanWin() && !ranWave5Setup480 && PortfolioModeAvailable(HotEvalMode.SetupAndSurvival))
                    {
                        ranWave5Setup480 = true;
                        RunPortfolioMember(SolverSearchProfile.Wide(480, 240_000),
                            HotEvalMode.SetupAndSurvival, enableEnhancedRetention: true);
                        if (!CanContinueWidening())
                            return;
                    }
                    if (CleanWin() && !ranPrimarySuffixLns && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                        ranPrimarySuffixLns = true;
                        if (!CanContinueWidening())
                            return;
                    }
                }

                if (CleanWin() && CanContinueWidening())
                {
                    RunWave5Enhanced();
                    if (!CanContinueWidening())
                        return;
                    if (!HasZeroHpLossPaidOnlyUpside())
                        RunStage4OrthogonalSpecializations();
                    if (!CanContinueWidening())
                        return;
                    if (CleanWin() && CanContinueWidening())
                    {
                        RunSuffixLns(CanContinueWidening, SuffixPhaseEnhanced);
                        ranEnhancedSuffixLns = true;
                        if (!CanContinueWidening())
                            return;
                    }
                }

                const int zeroPaidIndex = 1;
                HotEvalMode[] modes = [HotEvalMode.Balanced, HotEvalMode.Balanced, HotEvalMode.SetupAndSurvival, HotEvalMode.BaseScoreOnly, HotEvalMode.Offense];
                bool Eligible(int i) => i == zeroPaidIndex
                    ? !zeroPaidProvenDead
                        && CanWidenZeroPaid(PortfolioAllowsPaid(), hotPolicy.ConfiguredPotionPolicy, hotPolicy.ForcedPotionSlotMask,
                            priorPaidUse, bestKey.OptionalPaidPotionCount)
                    : PortfolioModeAvailable(modes[i]) && (modes[i] != HotEvalMode.Offense || BossTempoEligible());
                SolverSearchProfile?[] next =
                [
                    nextBalanced,
                    balanced,
                    SolverSearchProfile.Wide(640, 240_000),
                    SolverSearchProfile.Wide(640, 100_000),
                    SolverSearchProfile.Wide(640, 160_000),
                ];
                while (CanContinueWidening())
                {
                    int currentWidth = int.MaxValue;
                    for (int i = 0; i < modes.Length; i++)
                    {
                        if (next[i] is { } candidate && Eligible(i)
                            && candidate.BeamWidth < currentWidth)
                        {
                            currentWidth = candidate.BeamWidth;
                        }
                    }

                    if (currentWidth == int.MaxValue)
                        break;

                    // Economic upside can first appear at a wider rung. Join at that width.
                    if (next[zeroPaidIndex] is { } zero && zero.BeamWidth < currentWidth)
                        next[zeroPaidIndex] = WidenBeam(zero, currentWidth, ResolveActiveMemberNodeCeiling(), deterministicMode: detMode);

                    for (int i = 0; i < modes.Length && CanContinueWidening(); i++)
                    {
                        if (next[i] is not { } profile || profile.BeamWidth != currentWidth
                            || !Eligible(i))
                            continue;
                        HotPassOutcome pass = RunPortfolioMember(
                            profile,
                            modes[i],
                            zeroPaid: i == zeroPaidIndex,
                            paidPhaseOverride: true,
                            enableStructuralDedup: true);
                        SolverSearchProfile? widened = WidenAfter(
                            profile,
                            in pass,
                            portfolioWidthCeiling,
                            KeepEarlyBeamWidth(pass.HasVictory, in bestKey, in hotPolicy),
                            memberNodeCeiling: ResolveActiveMemberNodeCeiling(),
                            allowHorizonWiden: detMode && policy.DeterministicWidenUnwonOnHorizonStop && (!bestPass.HasVictory || !bestKey.Survives),
                            deterministicMode: detMode);
                        if (detMode && widened is { } nextCandidate && !IsStrictProfileAdvance(profile, nextCandidate))
                            widened = null;
                        next[i] = widened;
                    }

                    if (!ranDeepSuffixLns && currentWidth >= 960 && CanContinueWidening())
                    {
                        if (!ranWave5Enhanced && CanContinueWidening())
                            RunWave5Enhanced();
                        if (!ranPrimarySuffixLns && CanContinueWidening())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                            ranPrimarySuffixLns = true;
                        }
                        if (CleanWin() && !ranEnhancedSuffixLns && CanContinueWidening())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseEnhanced);
                            ranEnhancedSuffixLns = true;
                        }
                        if (CanContinueWidening())
                        {
                            RunSuffixLns(CanContinueWidening, SuffixPhaseDeep);
                            ranDeepSuffixLns = true;
                        }
                    }
                }

                if (CanContinueWidening())
                {
                    if (!ranWave5Enhanced)
                        RunWave5Enhanced();
                    if (!ranPrimarySuffixLns && CanContinueWidening())
                        RunSuffixLns(CanContinueWidening, SuffixPhaseBaseline);
                    if (CleanWin() && !ranEnhancedSuffixLns && CanContinueWidening())
                        RunSuffixLns(CanContinueWidening, SuffixPhaseEnhanced);
                    if (!ranDeepSuffixLns && CanContinueWidening())
                        RunSuffixLns(CanContinueWidening, SuffixPhaseDeep);
                }
            }

            bool portfolioStarted = portfolioEnabled && CanContinue();
            if (portfolioStarted)
                RunPortfolio();

            cancellationToken.ThrowIfCancellationRequested();
            if (policy.Interaction?.CurrentTakeoverRequest is { } takeoverRequest)
            {
                SolverResult? adoptedResult = takeoverRequest.Kind switch
                {
                    SearchTakeoverKind.AdoptRoute when takeoverRequest.RouteAdoptionSeed is { } requestedSeed
                        => requestedSeed.Materialize(),
                    SearchTakeoverKind.ApplyCurrentTurn
                        => livePreview?.TryMaterializeCurrentTurnAdoption(),
                    _ => null,
                };
                if (adoptedResult != null)
                {
                    adoptedResult.ResultScope = takeoverRequest.Kind == SearchTakeoverKind.ApplyCurrentTurn
                        ? SolverResultScope.CurrentTurnAdoption
                        : SolverResultScope.RouteAdoption;
                    adoptedResult.IsDefeatProven = false;
                    adoptedResult.ActionLimitTruncations = actionLimitTruncations;
                    adoptedResult.WasBudgetExtended = fullBudget.IsExtended;
                    adoptedResult.CompletedPassCount = passCount;
                    if (detMode)
                    {
                        bool adoptedWatchdogHit = fullBudget.IsTimeExpired || fullBudget.IsSafetyWatchdogTriggered;
                        adoptedResult.CompletedFullPassCount = fullPassCount;
                        adoptedResult.TotalCommittedParents = totalCommittedParents;
                        adoptedResult.TotalCommittedChildren = totalCommittedChildren;
                        adoptedResult.RetiredPortfolioModesMask = retiredPortfolioModes;
                        adoptedResult.SafetyWatchdogTriggered = adoptedWatchdogHit;
                        if (adoptedWatchdogHit)
                            adoptedResult.StopReason = SearchStopReason.TimeLimit;
                        adoptedResult.DeterministicStopKind = adoptedWatchdogHit
                            ? nameof(DeterministicStopKind.SafetyWatchdog)
                            : fullBudget.DetStopKind != DeterministicStopKind.None
                                ? fullBudget.DetStopKind.ToString()
                                : null;
                        adoptedResult.PeakNodeArenaCount = peakNodeArenaCount;
                        adoptedResult.PeakChoiceArenaCount = peakChoiceArenaCount;
                        adoptedResult.PeakPackedStateBytes = peakPackedStateBytes;
                        adoptedResult.PeakCompactionCombinedPackedBytes = peakCompactionCombinedPackedBytes;
                        adoptedResult.PeakTranspositionCount = peakTranspositionCount;
                        adoptedResult.DeterministicBoundaryTrace = fullBudget.SnapshotBoundaryTrace();
                    }
                    adoptedResult.TotalTranspositionPrunes = totalTtPrunes;
                    adoptedResult.EffectiveSearchDop = dop;
                    adoptedResult.OptionalPaidPotionCount = adoptedResult.ExactTerminalRouteKey?.OptionalPaidPotionCount
                        ?? bestKey.OptionalPaidPotionCount;
                    StampAggregateTelemetry(adoptedResult, totalExpanded, totalTransitions, totalChoices, totalAllocated,
                        totalGen0, totalGen1, totalGen2, totalGcPause, requestClock.Elapsed, passCount, stage, isPreliminary: false);
                    return adoptedResult;
                }
            }
            ValidateHardPotionConstraints(
                in bestKey,
                bestPass.HasBest,
                in hotPolicy,
                policy.PotionStrategy,
                allowPrePlayVictoryBypass: bestPass.HardPotionConstraintBypassedByPrePlayVictory);
            if (bestPass.HardPotionConstraintBypassedByPrePlayVictory)
            {
                policy.Diagnostics.Info(
                    $"[HotSearch] HARD_POTION_BYPASS reason=turn_setup_auto_pre_play_victory turn={hotPolicy.StartTurnNumber}");
            }
            PreserveIncumbent();

            SolverResult finalResult = materializedBest!;
            bool reachedNativeTarget = ReachedPlayerTarget();
            // Poll IsTimeExpired (safety watchdog) once under det_node_v1 before stamping
            // SafetyWatchdogTriggered, StopReason, and DeterministicStopKind so TimeLimit
            // can never be emitted with SafetyWatchdogTriggered == false.
            bool watchdogHit = detMode && (fullBudget.IsTimeExpired || fullBudget.IsSafetyWatchdogTriggered);
            bool detExtendedFirstWin = detMode && !watchdogHit && fullBudget.DetStopKind == DeterministicStopKind.ExtendedFirstWin;
            bool detNodeCapStop = detMode && !watchdogHit
                && fullBudget.DetStopKind is DeterministicStopKind.BaseNodeLimit or DeterministicStopKind.ExtendedNodeLimit;
            bool detStagStop = detMode && !watchdogHit && fullBudget.DetStopKind == DeterministicStopKind.Stagnation;
            bool stagnationEarlyStop = !watchdogHit && !certified && !practical && !reachedNativeTarget
                && !fullBudget.IsExtendedAndWon && !detExtendedFirstWin
                && (fullBudget.IsStagnationTriggered || detStagStop);
            bool hallwayEarlyStop = !watchdogHit && !certified && !practical && !reachedNativeTarget && hallwayEarlyStopTriggered;
            bool earlyStopTriggered = hallwayEarlyStop || stagnationEarlyStop;
            finalResult.EarlyStopTriggered = earlyStopTriggered;
            finalResult.StagnationEarlyStopTriggered = stagnationEarlyStop;
            finalResult.WasBudgetExtended = fullBudget.IsExtended;
            finalResult.CompletedPassCount = passCount;
            if (detMode)
            {
                finalResult.CompletedFullPassCount = fullPassCount;
                finalResult.TotalCommittedParents = totalCommittedParents;
                finalResult.TotalCommittedChildren = totalCommittedChildren;
                finalResult.RetiredPortfolioModesMask = retiredPortfolioModes;
                finalResult.SafetyWatchdogTriggered = watchdogHit;
                finalResult.PeakNodeArenaCount = peakNodeArenaCount;
                finalResult.PeakChoiceArenaCount = peakChoiceArenaCount;
                finalResult.PeakPackedStateBytes = peakPackedStateBytes;
                finalResult.PeakCompactionCombinedPackedBytes = peakCompactionCombinedPackedBytes;
                finalResult.PeakTranspositionCount = peakTranspositionCount;
            }
            finalResult.TotalTranspositionPrunes = totalTtPrunes;
            finalResult.EffectiveSearchDop = dop;
            finalResult.OptionalPaidPotionCount = bestKey.OptionalPaidPotionCount;
            SearchStopReason finalStopReason = watchdogHit ? SearchStopReason.TimeLimit
                : certified ? SearchStopReason.CertifiedCompletion
                : practical ? SearchStopReason.PracticalCompletion
                : reachedNativeTarget ? SearchStopReason.PlayerTarget
                : earlyStopTriggered ? SearchStopReason.PlayerTarget
                : (detExtendedFirstWin || detNodeCapStop) ? SearchStopReason.NodeLimit
                : (!detMode && (fullBudget.IsExtendedAndWon || fullBudget.IsTimeExpired)) ? SearchStopReason.TimeLimit
                : portfolioStarted ? SearchStopReason.ConfiguredPassesCompleted
                : lastStop is SearchStopReason.CertifiedCompletion or SearchStopReason.PlayerTarget
                    ? SearchStopReason.ConfiguredPassesCompleted
                    : lastStop;
            finalResult.StopReason = finalStopReason;
            finalResult.DeterministicStopKind = !detMode ? null
                : watchdogHit ? nameof(DeterministicStopKind.SafetyWatchdog)
                : (certified || practical || reachedNativeTarget) ? null
                : hallwayEarlyStop ? nameof(DeterministicStopKind.HallwayEarlyStop)
                : stagnationEarlyStop ? nameof(DeterministicStopKind.Stagnation)
                : fullBudget.DetStopKind != DeterministicStopKind.None ? fullBudget.DetStopKind.ToString()
                : null;
            if (detMode)
            {
                if (watchdogHit && !bestPass.HasVictory && finalResult.BoundaryReason == SearchBoundaryReason.None)
                {
                    finalResult.BoundaryReason = SearchBoundaryReason.TimeLimit;
                    finalResult.Snapshot = finalResult.Snapshot with { BoundaryReason = SearchBoundaryReason.TimeLimit };
                }
                else if (detNodeCapStop && !bestPass.HasVictory && finalResult.BoundaryReason == SearchBoundaryReason.None)
                {
                    finalResult.BoundaryReason = SearchBoundaryReason.NodeLimit;
                    finalResult.Snapshot = finalResult.Snapshot with { BoundaryReason = SearchBoundaryReason.NodeLimit };
                }
                fullBudget.RecordBoundaryTrace(
                    $"END:tot={totalCommittedParents}:tcc={totalCommittedChildren}:fp={fullPassCount}:p={passCount}:"
                    + $"stop={finalStopReason}:det={finalResult.DeterministicStopKind ?? "None"}:"
                    + $"ext={(fullBudget.IsExtended ? 1 : 0)}:wd={(watchdogHit ? 1 : 0)}");
                finalResult.DeterministicBoundaryTrace = fullBudget.SnapshotBoundaryTrace();
            }
            if (finalStopReason == SearchStopReason.TimeLimit
                && fullBudget.IsExtendedAndWon
                && finalResult.BoundaryReason == SearchBoundaryReason.None)
            {
                finalResult.BoundaryReason = SearchBoundaryReason.TimeLimit;
                finalResult.Snapshot = finalResult.Snapshot with { BoundaryReason = SearchBoundaryReason.TimeLimit };
            }
            finalResult.IsDefeatProven = defeatProven && !bestKey.Survives;
            finalResult.ActionLimitTruncations = actionLimitTruncations;
            StampAggregateTelemetry(finalResult, totalExpanded, totalTransitions, totalChoices, totalAllocated,
                totalGen0, totalGen1, totalGen2, totalGcPause, requestClock.Elapsed, passCount, stage, isPreliminary: false);

            EmitRolloutDiagnostics(in totalRolloutStats, policy);
            if (policy.MeasurePhasePerformance)
            {
                double tickToMs = 1000.0 / Stopwatch.Frequency;
                double nonRolloutAllocMb = (totalAllocated - totalRolloutStats.RolloutAllocatedBytes) / (1024.0 * 1024.0);
                double rolloutAllocMb = totalRolloutStats.RolloutAllocatedBytes / (1024.0 * 1024.0);
                policy.Diagnostics.Info(
                    $"HOT_PHASE_PROFILE totalMs={requestClock.Elapsed.TotalMilliseconds:F1} passes={passCount} dop={dop} " +
                    $"nodes={totalExpanded} trans={totalTransitions} choices={totalChoices} ttPrunes={totalTtPrunes} dupPrunes={totalDupPrunes} " +
                    $"stageMs={totalStageWall * tickToMs:F1} commitMs={totalCommitWall * tickToMs:F1} " +
                    $"pruneMidMs={totalPruneMidWall * tickToMs:F1} pruneTurnMs={totalPruneTurnWall * tickToMs:F1} " +
                    $"compactMs={totalCompactWall * tickToMs:F1} standPatMs={totalStandPatWall * tickToMs:F1} " +
                    $"rolloutMs={totalRolloutStats.RolloutElapsedMilliseconds:F1} " +
                    $"wCpu_choiceTreeMs={totalChoiceTreeCpu * tickToMs:F1} wCpu_choiceProbeMs={totalChoiceProbeCpu * tickToMs:F1} " +
                    $"wCpu_nonChoiceStepMs={totalNonChoiceStepCpu * tickToMs:F1} wCpu_packHashMs={totalPackHashCpu * tickToMs:F1} wCpu_evalMs={totalEvalCpu * tickToMs:F1} " +
                    $"expandAllocMB={nonRolloutAllocMb:F2} rolloutAllocMB={rolloutAllocMb:F2} " +
                    $"gc={totalGen0}/{totalGen1}/{totalGen2} gcPauseMs={totalGcPause.TotalMilliseconds:F1}");
            }
            return finalResult;
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    private static void StampAggregateTelemetry(
        SolverResult result,
        long totalExpanded,
        long totalTransitions,
        long totalChoices,
        long totalAllocated,
        int totalGen0,
        int totalGen1,
        int totalGen2,
        TimeSpan totalGcPause,
        TimeSpan totalElapsed,
        int passCount,
        int escalationStage,
        bool isPreliminary)
    {
        result.TotalExpandedNodes = totalExpanded;
        result.TotalTransitionCount = totalTransitions;
        result.TotalChoiceBranchesEvaluated = totalChoices;
        result.TotalWorkerAllocatedBytes = totalAllocated;
        result.TotalGen0Collections = totalGen0;
        result.TotalGen1Collections = totalGen1;
        result.TotalGen2Collections = totalGen2;
        result.TotalGcPauseDuration = totalGcPause;
        result.TotalSearchElapsed = totalElapsed;
        result.SingleSessionSearch = passCount <= 1;
        result.EscalationStage = escalationStage;
        result.IsPreliminary = isPreliminary;
    }

    internal static void ValidateHardPotionConstraints(
        in HotRouteKey bestKey,
        bool hasBest,
        in HotSearchPolicy hotPolicy,
        PotionStrategySnapshot strategy,
        bool allowPrePlayVictoryBypass = false)
    {
        if (!hotPolicy.HasHardPotionConstraint)
            return;
        if (hasBest && HotPotionPolicy.SatisfiesHardConstraints(in bestKey, in hotPolicy))
            return;
        if (hasBest && allowPrePlayVictoryBypass && bestKey.Won && bestKey.Survives)
            return;

        if (hotPolicy.HasForcedDirectives)
        {
            string forcedDesc = strategy.DescribeForcedUses();
            throw new PotionPolicyUnsatisfiedException(
                string.IsNullOrEmpty(forcedDesc)
                    ? "未能找到满足全部强制用药指令的合法路线。"
                    : $"未能找到满足强制用药指令（{forcedDesc}）的合法路线。");
        }

        throw new PotionPolicyUnsatisfiedException(
            $"未能找到满足至少使用 {hotPolicy.MinimumRequiredPotionUses} 瓶药水要求的合法路线。");
    }

    internal static HotPassOutcome RunBeamPass(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        SolverSearchProfile profile,
        HotSearchBudget budget,
        HotNodeArena nodeArena,
        ref PackedStateArena mainStateArena,
        ref PackedStateArena compactStateArena,
        HotTranspositionTable tt,
        HotBeamRetention retention,
        HotParallelExpander expander,
        HotRolloutEvaluator? rolloutEvaluator,
        int beamWidth,
        int maxNodesForPass,
        bool allowPaidOptionalPotions,
        bool allowZeroCostOptionalPotions,
        bool allowForcedPotions,
        int maxPotionUses,
        bool disableTt,
        HotEvalMode evalMode,
        bool preferPotionBuckets,
        ref HotIncumbentBound incumbent,
        Action<SolverProgress>? progressCallback,
        string phaseLabel,
        long reviewedOffset,
        bool enableTurnBoundaryRollouts = true,
        int rolloutHorizonTurns = 4,
        bool allowDeathSaveRescue = false,
        int lockedEndTurn = 0,
        RouteFoundCallback? firstRoute = null,
        bool enableChoiceLookahead = true,
        bool enableStructuralDedup = false,
        bool enableEnhancedRetention = false,
        HotSuffixCheckpointSeed? checkpointSeed = null,
        bool relaxRunEndingOngoingHp = false,
        byte choiceScreeningTier = 0,
        int maxOptionalPaidPotions = -1,
        int maxOptionalPotionStrategicCost = -1,
        int minPaidPotionTurn = 0,
        HotTurn1TabuFilter turn1Tabu = default,
        HotLivePreviewState? livePreview = null,
        SearchPhaseKind phaseKind = SearchPhaseKind.None,
        int phaseFocusTurn = 0,
        long totalTransitionsOffset = 0,
        long totalChoicesOffset = 0,
        long totalAllocatedOffset = 0,
        HotTrackUpperBound? externalZeroPaidUpperBound = null,
        HotTrackUpperBound? externalPaidUpperBound = null,
        bool allowExportZeroPaidUpperBound = true,
        bool allowExportPaidUpperBound = true,
        bool disableDuplicateHandPruning = false,
        bool disableCertifiedIncumbentPruning = false,
        bool disableUpperBoundEarlyStop = false,
        bool disableNoOpPotionPruning = false,
        bool disablePostVictoryTurnCap = false,
        int passIndex = 1,
        long totalTtPrunesOffset = 0,
        HotSafeWinTracker? safeWinTracker = null,
        long reviewedCommittedOffset = 0)
    {
        expander.PrepareBatch(ParentBatchSize);
        if (enableTurnBoundaryRollouts && rolloutHorizonTurns > 0)
            rolloutEvaluator?.PrepareBatch(RolloutBatchSize);
        Stopwatch passClock = Stopwatch.StartNew();
        int gen0Start = GC.CollectionCount(0);
        int gen1Start = GC.CollectionCount(1);
        int gen2Start = GC.CollectionCount(2);
        TimeSpan gcPauseStart = GC.GetTotalPauseDuration();
        int peakTranspositionCount = 0;
        int peakStandPatCacheCount = 0;

        CombatHotState rootState = rootBundle.RootState;
        CombatHotState passRootState = checkpointSeed is { } cpSeed ? cpSeed.State : rootBundle.RootState;
        HotColdSidecar? passRootCold = checkpointSeed is { } cpSeedCold ? cpSeedCold.Cold : rootBundle.RootCold;
        int passStartTurn = checkpointSeed is { } cpSeedTurn ? cpSeedTurn.CheckpointTurn : hotPolicy.StartTurnNumber;
        int rootPackedSize = HotStatePacker.ComputePackedSize(in passRootState);
        Span<byte> rootBuf = mainStateArena.Reserve(rootPackedSize);
        int rootWritten = HotStatePacker.Pack(ref passRootState, ref passRootCold, rootBuf, canonicalize: true);
        HotStateHandle rootHandle = mainStateArena.CommitReserved(rootWritten);
        HotHash128 rootHash = HotHash.ComputeHash(mainStateArena.GetSpan(rootHandle), passRootCold);

        int seedPotionStrategicCost = checkpointSeed is { } cpCost ? cpCost.PotionStrategicCost : 0;
        ushort seedPotionMask = checkpointSeed is { } cpMask ? cpMask.PotionMask : (ushort)0;
        ushort seedActionCount = checkpointSeed is { } cpAct ? cpAct.ActionCount : (ushort)0;
        byte seedPotionCount = checkpointSeed is { } cpPCount ? cpPCount.PotionCount : (byte)0;
        byte seedExplicitPotionCount = checkpointSeed is { } cpExp ? cpExp.ExplicitPotionCount : (byte)0;
        byte seedOptionalPaidCount = checkpointSeed is { } cpOpt ? cpOpt.OptionalPaidPotionCount : (byte)0;
        byte seedAmbergrisCount = checkpointSeed is { } cpAmb ? cpAmb.AmbergrisCount : (byte)0;
        byte seedActionsThisTurn = checkpointSeed is { } cpAtt ? cpAtt.ActionsThisTurn : (byte)0;
        int seedNetPotionCostCenti = checkpointSeed.HasValue
            ? HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(seedPotionStrategicCost, seedOptionalPaidCount, in hotPolicy)
            : 0;

        HotFastSummary rootSummary = HotEvaluator.ExtractStage1(in passRootState, in hotPolicy, passRootCold, rootBundle.Rules);
        HotEvaluator.EvaluateState(
            in passRootState,
            passRootCold,
            rootBundle.Rules,
            in hotPolicy,
            in evalLookup,
            in rootSummary,
            netPotionCostCenti: seedNetPotionCostCenti,
            actionCount: seedActionCount,
            evalMode: evalMode,
            out HotEvalFeatures rootEval,
            computeStructSigs: enableEnhancedRetention,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);

        HotNodeFlags rootFlags = HotNodeFlags.IsRoot;
        if (rootSummary.DeathSaveUseCount > 0)
            rootFlags |= HotNodeFlags.HasDeathSave;
        if (rootSummary.ForfeitsGold)
            rootFlags |= HotNodeFlags.ForfeitsGold;
        if (rootEval.HasTheftEscaped || rootSummary.ForfeitsGold)
            rootFlags |= HotNodeFlags.TheftEscaped;
        if (rootSummary.AllGrowthTargetsSatisfied)
            rootFlags |= HotNodeFlags.AllGrowthTargetsSatisfied;
        if (rootSummary.AllRelicTargetsSatisfied)
            rootFlags |= HotNodeFlags.AllRelicTargetsSatisfied;

        HotSearchNode rootNode = new()
        {
            Hash = rootHash,
            Score = rootEval.Score,
            SubtreeHazardFlags = (byte)rootSummary.SubtreeHazardFlags,
            RolloutScore = 0,
            Cold = passRootCold,
            StateHandle = rootHandle,
            ParentId = -1,
            ChoiceOffset = -1,
            HpLost = rootSummary.HpLost,
            HpRecovered = rootSummary.HpRecovered,
            PlayerHp = rootSummary.PlayerHp,
            EnemyHp = rootSummary.EnemyHpSum,
            EnemyDistSig = rootEval.EnemyDistSig,
            DeckStructSig = rootEval.DeckStructSig,
            SetupScore = rootEval.SetupScore,
            BoardInvestment = rootEval.BoardInvestment,
            MaxDarkEvoke = rootEval.MaxDarkEvoke,
            TotalPoisonAndDoom = rootEval.TotalPoisonAndDoom,
            PlayerMaxHpDelta = (short)Math.Clamp(hotPolicy.InitialPlayerMaxHp - rootSummary.PlayerMaxHp, short.MinValue, short.MaxValue),
            PlayerBlock = (short)Math.Clamp(rootSummary.PlayerBlock, 0, short.MaxValue),
            EffectiveDefense = rootEval.EffectiveDefense,
            OptionalityScore = rootEval.OptionalityScore,
            OutstandingStolen = (short)Math.Clamp(rootSummary.OutstandingStolen, 0, short.MaxValue),
            GrowthHpCredit = rootSummary.GrowthHpCredit,
            PotionInventoryCreditHp = rootSummary.PotionInventoryCreditHp,
            RelicHpCredit = rootSummary.RelicHpCredit,
            RelicHealingHpCredit = rootSummary.RelicHealingHpCredit,
            RelicSatisfiedMask = rootSummary.RelicSatisfiedMask,
            RelicDistance = rootSummary.RelicDistance,
            RelicSatisfiedPriority = rootSummary.RelicSatisfiedPriority,
            FeedCount = rootSummary.FeedCount,
            CardPlayTargetProgress = rootSummary.CardPlayTargetProgress,
            CardPlayTargetSum = rootSummary.CardPlayTargetSum,
            AllCardPlayTargetsSatisfied = rootSummary.AllCardPlayTargetsSatisfied,
            CardPlayTargetsActive = hotPolicy.HasCardPlayTargets,
            PotionStrategicCost = seedPotionStrategicCost,
            DeathSaveHpRestored = (short)Math.Clamp(rootSummary.DeathSaveHpRestored, 0, short.MaxValue),
            PotionMask = seedPotionMask,
            ActionCount = seedActionCount,
            GrowthRewardCount = (ushort)Math.Clamp(rootSummary.GrowthRewardCount, 0, ushort.MaxValue),
            Flags = rootFlags,
            Action = default,
            ChoiceCount = 0,
            PotionCount = seedPotionCount,
            ExplicitPotionCount = seedExplicitPotionCount,
            OptionalPaidPotionCount = seedOptionalPaidCount,
            AmbergrisCount = seedAmbergrisCount,
            AlchemizeCount = rootSummary.AlchemizeCount,
            EmptyPotionSlots = rootSummary.EmptyPotionSlots,
            Energy = (byte)Math.Clamp(rootSummary.Energy, 0, byte.MaxValue),
            Turn = (byte)Math.Clamp(rootSummary.Turn, 0, byte.MaxValue),
            ActionsThisTurn = seedActionsThisTurn,
            AliveEnemyCount = rootSummary.AliveEnemyCount,
            RevivingEnemyCount = rootSummary.RevivingEnemyCount,
            PlayableHandCount = rootEval.PlayableHandCount,
            DeathSaveUseCount = rootSummary.DeathSaveUseCount,
            Outcome = rootSummary.Outcome,
        };

        int rootNodeId = nodeArena.AddNode(in rootNode);
        HotRouteKey rootKey = HotRouteQuality.Capture(in rootNode, in hotPolicy);

        int effectiveMaxCardBranches = ResolveEffectiveMaxCardBranches(profile.MaxCardBranchesPerNode);
        bool turnBoundaryRolloutsActive = enableTurnBoundaryRollouts
            && rolloutEvaluator != null
            && rolloutHorizonTurns > 0;

        HotWaveExpansionConfig waveConfig = new(
            allowPaidOptionalPotions: allowPaidOptionalPotions,
            allowZeroCostOptionalPotions: allowZeroCostOptionalPotions,
            allowForcedPotions: allowForcedPotions,
            maxPotionUses: maxPotionUses,
            maxCardBranchesPerNode: effectiveMaxCardBranches,
            maxHandChoiceBranches: profile.MaxHandChoiceBranchesPerAction,
            maxPileChoiceBranches: profile.MaxPileChoiceBranchesPerAction,
            evalMode: evalMode,
            enableTurnBoundaryRollouts: turnBoundaryRolloutsActive,
            enableChoiceLookahead: enableChoiceLookahead,
            enableStructuralDedup: enableStructuralDedup,
            computeStructSigs: enableEnhancedRetention,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp,
            choiceScreeningTier: choiceScreeningTier,
            maxOptionalPaidPotions: maxOptionalPaidPotions,
            maxOptionalPotionStrategicCost: maxOptionalPotionStrategicCost,
            minPaidPotionTurn: minPaidPotionTurn,
            allowPaidOptionalPotionsInContinuation: allowPaidOptionalPotions,
            disableDuplicateHandPruning: disableDuplicateHandPruning,
            disableCertifiedIncumbentPruning: disableCertifiedIncumbentPruning,
            disableNoOpPotionPruning: disableNoOpPotionPruning,
            allowZeroCostOptionalPotionsInContinuation: allowZeroCostOptionalPotions,
            allowForcedPotionsInContinuation: allowForcedPotions);
        HotWaveExpansionConfig standPatConfig = new(
            allowPaidOptionalPotions: false,
            allowZeroCostOptionalPotions: false,
            allowForcedPotions: false,
            maxPotionUses: maxPotionUses,
            maxCardBranchesPerNode: 0,
            maxHandChoiceBranches: profile.MaxHandChoiceBranchesPerAction,
            maxPileChoiceBranches: profile.MaxPileChoiceBranchesPerAction,
            evalMode: evalMode,
            enableTurnBoundaryRollouts: turnBoundaryRolloutsActive,
            endTurnOnly: true,
            enableChoiceLookahead: enableChoiceLookahead,
            enableStructuralDedup: enableStructuralDedup,
            computeStructSigs: enableEnhancedRetention,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp,
            choiceScreeningTier: choiceScreeningTier,
            maxOptionalPaidPotions: maxOptionalPaidPotions,
            maxOptionalPotionStrategicCost: maxOptionalPotionStrategicCost,
            minPaidPotionTurn: minPaidPotionTurn,
            allowPaidOptionalPotionsInContinuation: allowPaidOptionalPotions,
            disableDuplicateHandPruning: disableDuplicateHandPruning,
            disableCertifiedIncumbentPruning: disableCertifiedIncumbentPruning,
            disableNoOpPotionPruning: disableNoOpPotionPruning,
            allowZeroCostOptionalPotionsInContinuation: allowZeroCostOptionalPotions,
            allowForcedPotionsInContinuation: allowForcedPotions);

        (int earlyTurnBoundaryWidth, int earlyMidTurnWidth) = EarlyWidths(beamWidth);
        int maxFrontierWidth = Math.Max(beamWidth, earlyTurnBoundaryWidth);
        int maxMidTurnWidth = Math.Max(beamWidth, earlyMidTurnWidth);

        List<int> currentTurnFrontier = new(maxFrontierWidth) { rootNodeId };
        List<int> activeFrontier = new(maxFrontierWidth);
        int maxNextTurnPruneTarget = Math.Max(maxFrontierWidth * 3, 1536);
        int candidateCapacity = Math.Max(Math.Max(maxMidTurnWidth * 8, maxFrontierWidth * 4), 4096);
        retention.PrepareMember(candidateCapacity, maxNextTurnPruneTarget);
        List<int> nextStepCandidates = new(candidateCapacity);
        List<int> nextTurnCandidates = new(candidateCapacity);
        List<int> turnSetupEndedTurnNodes = [];
        List<int> victories = new(64);
        int[]? pruneOutBuf = null;
        int[]? shortlistBuf = null;
        int[]? nextTurnPruneBuf = null;
        int[]? parentTailBuf = null;
        Span<int> standPatBuf = stackalloc int[StandPatTopK];

        HotWaveStats stats = default;
        HotRolloutStats rolloutStats = default;
        int bestVictoryId = -1;
        HotRouteKey bestVictoryKey = default;
        bool hasVictory = false;
        bool prePlayVictoryBypassedHardPotionConstraint = false;

        int bestCompletedTurnOngoingId = -1;
        HotRouteKey bestCompletedTurnOngoingKey = default;
        int bestCompletedTurnOngoingTurn = -1;
        bool hasCompletedTurnOngoing = false;

        int bestMidTurnOngoingId = -1;
        HotRouteKey bestMidTurnOngoingKey = default;
        bool hasMidTurnOngoing = false;

        int bestFallbackId = rootNodeId;
        HotRouteKey bestFallbackKey = rootKey;
        bool hasBestFallback = false;
        int bestExtraTurnT1NodeId = -1;
        long bestExtraTurnT1Score = long.MinValue;
        ulong bestExtraTurnT1HashLo = ulong.MaxValue;
        ulong bestExtraTurnT1HashHi = ulong.MaxValue;

        int incumbentUpdates = 0;
        bool stopTargetReached = false;
        SearchBoundaryReason boundaryReason = SearchBoundaryReason.None;
        int searchedTurns = 0;
        long lastProgressReportMs = livePreview != null
            ? -HotSearchConstants.ProgressScalarIntervalMilliseconds
            : -HotSearchConstants.ProgressUiIntervalMilliseconds;

        void NotifyPassVictoryObserved(in HotSearchPolicy policyRef)
        {
            if (checkpointSeed.HasValue || !hasVictory || bestVictoryId < 0)
                return;
            if (!bestVictoryKey.Won || !bestVictoryKey.Survives)
                return;
            if (budget.IsDeterministicNodeMode)
            {
                if (!HotPotionPolicy.SatisfiesHardConstraints(in bestVictoryKey, in policyRef)
                    && !prePlayVictoryBypassedHardPotionConstraint)
                {
                    return;
                }
                budget.SyncDeterministicCommittedParents(reviewedCommittedOffset + stats.CommittedParents);
            }
            budget.NotifyVictory();
            safeWinTracker?.ObserveArenaNode(nodeArena, bestVictoryId);
        }

        bool CheckDeterministicWaveBoundary(int waveTurnLayer, int waveActionDepth, bool hasRemainingWork, bool allowExtension = true)
        {
            if (!budget.IsDeterministicNodeMode || !hasRemainingWork)
                return false;
            long totalCommittedNow = reviewedCommittedOffset + stats.CommittedParents;
            budget.SyncDeterministicCommittedParents(totalCommittedNow);
            // Suffix passes never update victory/stagnation anchors or trigger stagnation/extended-first-win
            // mid-pass because joined routes are not verified from root until RunSuffixJob completes.
            bool allowWinDrivenStop = !checkpointSeed.HasValue;
            DeterministicStopKind kind = budget.EvaluateDeterministicBoundary(
                allowStagnation: allowWinDrivenStop,
                allowExtendedFirstWin: allowWinDrivenStop,
                out bool justExtended,
                allowExtension: allowExtension);
            if (justExtended)
            {
                budget.RecordBoundaryTrace(
                    $"W{passIndex}:t={waveTurnLayer}:d={waveActionDepth}:cp={stats.CommittedParents}:tot={totalCommittedNow}:won={(hasVictory ? 1 : 0)}:ev=extend");
            }
            if (kind == DeterministicStopKind.None)
                return false;
            budget.RecordBoundaryTrace(
                $"W{passIndex}:t={waveTurnLayer}:d={waveActionDepth}:cp={stats.CommittedParents}:tot={totalCommittedNow}:won={(hasVictory ? 1 : 0)}:ev={kind}");
            boundaryReason = kind == DeterministicStopKind.SafetyWatchdog
                ? SearchBoundaryReason.TimeLimit
                : SearchBoundaryReason.NodeLimit;
            return true;
        }

        int bestSeenEnemyHp = rootSummary.EnemyHpSum;
        int bestSeenAliveEnemies = rootSummary.AliveEnemyCount + rootSummary.RevivingEnemyCount;
        int bestSeenMaxDarkEvoke = rootEval.MaxDarkEvoke;
        int bestSeenPoisonAndDoom = rootEval.TotalPoisonAndDoom;
        int bestSeenBoardInvestment = rootEval.BoardInvestment;
        int bestSeenStrategyGoalHpCredit = hotPolicy.HasAnyStrategyTargets ? rootSummary.StrategyGoalHpCredit : 0;
        int bestSeenStrategyGoalCount = hotPolicy.HasAnyStrategyTargets ? rootSummary.StrategyGoalCount : 0;
        int bestSeenCardPlayTargetProgress = rootSummary.CardPlayTargetProgress;
        int bestSeenCardPlayTargetSum = rootSummary.CardPlayTargetSum;
        ushort seenRelicSatisfiedMask = hotPolicy.HasRelicTargets ? rootSummary.RelicSatisfiedMask : (ushort)0;
        int turnsWithoutProgress = 0;
        int baseMaxTurns = hotPolicy.IsBossEncounter ? BossExtendedMaxSearchTurns : DefaultMaxSearchTurns;
        int turnOffset = Math.Max(0, passStartTurn - hotPolicy.StartTurnNumber);
        int maxTurnsForPass = lockedEndTurn > 0
            ? Math.Max(1, lockedEndTurn - passStartTurn + 1)
            : Math.Max(1, baseMaxTurns - turnOffset);
        int initialMaxTurnsForPass = maxTurnsForPass;
        bool waterfallGiant = false;
        for (int r = 0; r < rootState.RosterCount; r++)
        {
            if (hotPolicy.WaterfallGiantDefId != 0
                && rootState.Enemies[rootState.ActiveEnemyRoster[r]].MonsterDefId == hotPolicy.WaterfallGiantDefId)
            {
                waterfallGiant = true;
                break;
            }
        }
        retention.BaseScoreOnly = evalMode == HotEvalMode.BaseScoreOnly;
        bool lastTurnHitPerTurnNodeCap = false;
        bool anyTurnHitPerTurnNodeCap = false;
        bool anyLossyTruncation = false;
        bool stoppedByExternalBound = false;
        SearchStopReason horizonStopReason = SearchStopReason.None;

        bool isRestrictedPass = turn1Tabu.IsActive
            || maxOptionalPaidPotions >= 0
            || maxOptionalPotionStrategicCost >= 0
            || minPaidPotionTurn > 0;
        // P1-6: IsProvableNoOpPotionUse retains all belt-credit, hard-constraint, Entropic/Alchemize, and
        // hook-triggering actions; any remaining skipped no-op potion increments stats.NoOpPotionsPruned,
        // which invalidates both L2 prefix bounds and optimality/no-victory certificates.
        bool isNoOpPotionCertBlocked = false;
        bool passCoversZeroPaid = allowExportZeroPaidUpperBound
            && DoesPassCoverGlobalZeroPaidTrack(
                in hotPolicy,
                allowZeroCostOptionalPotions,
                allowForcedPotions,
                maxPotionUses,
                isRestrictedPass,
                checkpointSeed.HasValue);
        bool passCoversPaid = allowExportPaidUpperBound
            && DoesPassCoverGlobalPaidTrack(
                in hotPolicy,
                allowPaidOptionalPotions,
                allowZeroCostOptionalPotions,
                allowForcedPotions,
                maxPotionUses,
                isRestrictedPass,
                checkpointSeed.HasValue);
        bool canTrackZeroPaidPrefix = !disableUpperBoundEarlyStop
            && passCoversZeroPaid
            && (HotEconomicUpperBounds.CanComputeNodeUpperBound(in hotPolicy, allowPaidOptionalPotions: false)
                || hotPolicy.CanSubtreeBecomeBounded);
        bool canTrackPaidPrefix = !disableUpperBoundEarlyStop
            && passCoversPaid
            && (HotEconomicUpperBounds.CanComputeNodeUpperBound(in hotPolicy, allowPaidOptionalPotions: true)
                || hotPolicy.CanSubtreeBecomeBounded);
        bool canTrackUpperBounds = canTrackZeroPaidPrefix || canTrackPaidPrefix;
        bool hadExternalIncumbent = incumbent.HasCertifiedOverallBound || incumbent.HasCertifiedZeroPotionBound;

        HotPassBoundLedger boundLedger = new()
        {
            ZeroPaidUpperBound = externalZeroPaidUpperBound ?? HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in hotPolicy),
            PaidUpperBound = externalPaidUpperBound ?? HotEconomicUpperBounds.ComputeStaticPaidCeiling(in hotPolicy),
            BestZeroPaidWinBound = HotTrackUpperBound.Dead,
            BestPaidWinBound = HotTrackUpperBound.Dead,
            DroppedZeroPaidBound = HotTrackUpperBound.Dead,
            DroppedPaidBound = HotTrackUpperBound.Dead,
            DroppedAnyUnprovenWin = false,
        };
        HotTrackUpperBound prunedZeroBound = HotTrackUpperBound.Dead;
        HotTrackUpperBound prunedPaidBound = HotTrackUpperBound.Dead;
        KeptNodeStampSet keptNodeSet = default;

        bool prevAllowDeathSaveRescue = retention.AllowDeathSaveRescue;
        retention.AllowDeathSaveRescue = allowDeathSaveRescue;

        try
        {
            if (livePreview != null)
            {
                livePreview.PublishProgress(
                    currentTurn: passStartTurn,
                    completedTurnLayers: turnOffset,
                    playDepth: 0,
                    expandedNodes: 0,
                    reviewedWorldlines: reviewedOffset,
                    maxNodes: maxNodesForPass,
                    frontierNodes: currentTurnFrontier.Count,
                    endedNodes: 0,
                    phaseLabel: phaseLabel,
                    phaseKind: phaseKind,
                    phaseFocusTurn: phaseFocusTurn,
                    requestBudgetMs: (int)Math.Min(int.MaxValue, budget.SoftTimeBudgetMilliseconds),
                    fallbackInterim: null,
                    force: false,
                    passIndex: passIndex,
                    transpositionPrunes: totalTtPrunesOffset,
                    activeTranspositionEntries: tt.ActiveEntryCount);
            }

            pruneOutBuf = ArrayPool<int>.Shared.Rent(maxFrontierWidth);
            shortlistBuf = ArrayPool<int>.Shared.Rent(Math.Max(maxFrontierWidth * 2, 128));
            nextTurnPruneBuf = ArrayPool<int>.Shared.Rent(maxNextTurnPruneTarget);
            parentTailBuf = ArrayPool<int>.Shared.Rent(maxFrontierWidth);
            Span<int> unexpandedParents = parentTailBuf.AsSpan(0, maxFrontierWidth);

            // ---- DEPTH-0 TURN SETUP EXPANSION (GamblingChip / ToolsOfTheTrade / HistoryCourse / Dread / Entropy / Toolbox) ----
            retention.ClearTurnSetupGroups();
            if (!checkpointSeed.HasValue && hotPolicy.IncludeTurnSetup && !budget.IsTimeExpired && !budget.IsTakeoverRequested && HotCombatEngine.HasPendingTurnSetup(in passRootState))
            {
                // Full Depth-0 expansion (#294 Pillar 2): never starve TurnSetup options before Turn-1 plays.
                // P0-5: TurnSetup cannot enumerate potions on this step, but descendants CAN spend paid potions
                // whenever allowPaidOptionalPotions is true for the enclosing pass.
                int setupBranchCap = Math.Max(beamWidth, 64);
                HotWaveExpansionConfig setupConfig = new(
                    allowPaidOptionalPotions: false,
                    allowZeroCostOptionalPotions: false,
                    allowForcedPotions: false,
                    maxPotionUses: -1,
                    maxCardBranchesPerNode: effectiveMaxCardBranches,
                    maxHandChoiceBranches: setupBranchCap,
                    maxPileChoiceBranches: setupBranchCap,
                    evalMode: evalMode,
                    allowEndTurn: false,
                    enableTurnBoundaryRollouts: turnBoundaryRolloutsActive,
                    enableChoiceLookahead: enableChoiceLookahead,
                    enableStructuralDedup: enableStructuralDedup,
                    computeStructSigs: enableEnhancedRetention,
                    relaxRunEndingOngoingHp: relaxRunEndingOngoingHp,
                    allowPaidOptionalPotionsInContinuation: allowPaidOptionalPotions && maxPotionUses != 0,
                    disableDuplicateHandPruning: disableDuplicateHandPruning,
                    disableCertifiedIncumbentPruning: disableCertifiedIncumbentPruning,
                    disableNoOpPotionPruning: disableNoOpPotionPruning,
                    allowZeroCostOptionalPotionsInContinuation: allowZeroCostOptionalPotions && maxPotionUses != 0,
                    allowForcedPotionsInContinuation: allowForcedPotions && maxPotionUses != 0);

                HotIncumbentBound frozenIncumbent = incumbent;
                int setupPrunesBefore = stats.IncumbentPrunes;
                Span<int> rootSlice = stackalloc int[1];
                rootSlice[0] = rootNodeId;

                nextStepCandidates.Clear();
                turnSetupEndedTurnNodes.Clear();
                victories.Clear();

                var setupBatch = expander.StageWave(rootSlice, nodeArena, mainStateArena, rootBundle.Rules,
                    in hotPolicy, in evalLookup, rootPotionCosts, in setupConfig, in frozenIncumbent,
                    ref stats, budget.CancellationToken);
                MergeWaveDroppedBounds(expander, canTrackZeroPaidPrefix, canTrackPaidPrefix, ref boundLedger);
                expander.CommitWave(setupBatch, mainStateArena, tt, disableTt, nextStepCandidates,
                    turnSetupEndedTurnNodes, victories, ref bestFallbackId, ref bestFallbackKey, ref hasBestFallback, ref stats);
                if (stats.IncumbentPrunes > setupPrunesBefore)
                {
                    RecordPruneThreshold(
                        in frozenIncumbent, in hotPolicy, waveAllowPaid: allowPaidOptionalPotions,
                        ref prunedZeroBound, ref prunedPaidBound);
                }
                stats.PeakNextTurnCandidates = turnSetupEndedTurnNodes.Count;

                ProcessVictories(
                    victories,
                    nodeArena,
                    in hotPolicy,
                    rootPotionCosts,
                    in rootState,
                    rootBundle.Rules,
                    ref bestVictoryId,
                    ref bestVictoryKey,
                    ref hasVictory,
                    ref incumbent,
                    ref incumbentUpdates,
                    ref stopTargetReached, allowPaidOptionalPotions,
                    canCertifyTurn1BfsScore: false, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                    ref boundLedger, ref firstRoute, in stats);
                NotifyPassVictoryObserved(in hotPolicy);

                bool turnSetupExhaustedWithoutTruncation =
                    !stats.HardCapacityLimitReached
                    && stats.BranchTruncations == 0
                    && !stats.HitHandChoiceLimit
                    && !stats.HitPileChoiceLimit
                    && !stats.HitBeamLimit
                    && stats.CapacityExceededDrops == 0
                    && stats.EmittedByteDrops == 0
                    && stats.ActionLimitTruncations == 0
                    && stats.DuplicateCardsPruned == 0
                    && stats.UnverifiedChoicePrunes == 0
                    && stats.NoOpPotionsPruned == 0
                    && stats.IncumbentPrunes == 0
                    && stats.FingerprintOnlyTranspositionPrunes == 0
                    && !budget.IsTimeExpired
                    && !budget.IsTakeoverRequested;

                if (!hasVictory
                    && hotPolicy.HasHardPotionConstraint
                    && turnSetupExhaustedWithoutTruncation
                    && victories.Count > 0
                    && nextStepCandidates.Count == 0
                    && turnSetupEndedTurnNodes.Count == 0
                    && TrySelectPrePlayAutoVictory(
                        victories,
                        nodeArena,
                        in hotPolicy,
                        ref bestVictoryId,
                        ref bestVictoryKey,
                        ref hasVictory))
                {
                    prePlayVictoryBypassedHardPotionConstraint = true;
                    NotifyPassVictoryObserved(in hotPolicy);
                    if (firstRoute != null)
                    {
                        firstRoute(bestVictoryId, in bestVictoryKey, in stats);
                        firstRoute = null;
                    }
                }

                UpdateBestOngoing(nextStepCandidates, nodeArena, in hotPolicy, ref bestMidTurnOngoingId, ref bestMidTurnOngoingKey, ref hasMidTurnOngoing);
                UpdateBestCompletedTurnOngoing(
                    turnSetupEndedTurnNodes,
                    nodeArena,
                    in hotPolicy,
                    ref bestCompletedTurnOngoingId,
                    ref bestCompletedTurnOngoingKey,
                    ref bestCompletedTurnOngoingTurn,
                    ref hasCompletedTurnOngoing);

                currentTurnFrontier.Clear();
                if (!stopTargetReached && !stats.HardCapacityLimitReached
                    && (nextStepCandidates.Count > 0 || turnSetupEndedTurnNodes.Count > 0))
                {
                    if (budget.IsExtendedAndWon)
                        boundaryReason = SearchBoundaryReason.TimeLimit;
                    else
                        _ = CheckDeterministicWaveBoundary(waveTurnLayer: -1, waveActionDepth: 0, hasRemainingWork: true, allowExtension: false);
                }
                if (!stopTargetReached && !stats.HardCapacityLimitReached
                    && boundaryReason is not (SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit)
                    && nextStepCandidates.Count > 0)
                {
                    ReadOnlySpan<int> setupInput = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nextStepCandidates);
                    bool useSetupRollout = false;

                    // Keep 100% of setup nodes when Count <= beamWidth; only roll out & prune when Count > beamWidth
                    // (e.g. GamblingChip on 7-10 cards or stacked turn-1 setups).
                    if (setupInput.Length > beamWidth
                        && turnBoundaryRolloutsActive
                        && rolloutEvaluator != null)
                    {
                        int shortlistCap = Math.Min(setupInput.Length, beamWidth * 2);
                        int shortlistCount;
                        if (setupInput.Length > shortlistCap)
                        {
                            shortlistCount = retention.PruneLayer(
                                setupInput,
                                nodeArena,
                                shortlistCap,
                                shortlistBuf.AsSpan(0, shortlistCap),
                                in hotPolicy,
                                isTurnBoundary: false,
                                preferPotionBuckets: false,
                                useRolloutScores: false,
                                turnLayer: 0,
                                allowDeathSaveRescue: allowDeathSaveRescue,
                                isPreRolloutShortlist: true);
                        }
                        else
                        {
                            setupInput.CopyTo(shortlistBuf);
                            shortlistCount = setupInput.Length;
                        }

                        victories.Clear();
                        useSetupRollout = EvaluateRolloutBatches(
                            rolloutEvaluator, shortlistBuf.AsSpan(0, shortlistCount),
                            nodeArena,
                            mainStateArena,
                            rootBundle.Rules,
                            in hotPolicy,
                            in evalLookup,
                            evalMode,
                            Math.Min(2, maxTurnsForPass),
                            victories,
                            hasVictory,
                            in bestVictoryKey,
                            ref rolloutStats,
                            budget,
                            relaxRunEndingOngoingHp);
                        stats.NodeArenaLimitReached |= rolloutStats.NodeArenaLimitReached;
                        if (!useSetupRollout && !stats.NodeArenaLimitReached)
                            boundaryReason = SearchBoundaryReason.TimeLimit;

                        if (victories.Count > 0)
                        {
                            ProcessVictories(
                                victories,
                                nodeArena,
                                in hotPolicy,
                                rootPotionCosts,
                                in rootState,
                                rootBundle.Rules,
                                ref bestVictoryId,
                                ref bestVictoryKey,
                                ref hasVictory,
                                ref incumbent,
                                ref incumbentUpdates,
                                ref stopTargetReached, allowPaidOptionalPotions,
                                canCertifyTurn1BfsScore: false, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                                ref boundLedger, ref firstRoute, in stats);
                            NotifyPassVictoryObserved(in hotPolicy);
                        }

                        setupInput = shortlistBuf.AsSpan(0, shortlistCount);
                    }

                    if (!stopTargetReached && !stats.HardCapacityLimitReached
                        && boundaryReason == SearchBoundaryReason.None)
                    {
                        if (budget.IsExtendedAndWon)
                            boundaryReason = SearchBoundaryReason.TimeLimit;
                        else
                            _ = CheckDeterministicWaveBoundary(waveTurnLayer: -1, waveActionDepth: 1, hasRemainingWork: true, allowExtension: false);
                    }

                    if (!stopTargetReached && !stats.HardCapacityLimitReached
                        && boundaryReason is not (SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit))
                    {
                        int setupKept = retention.PruneLayer(
                            setupInput,
                            nodeArena,
                            beamWidth,
                            pruneOutBuf.AsSpan(0, beamWidth),
                            in hotPolicy,
                            isTurnBoundary: false,
                            preferPotionBuckets: false,
                            useRolloutScores: useSetupRollout,
                            turnLayer: 0,
                            allowDeathSaveRescue: allowDeathSaveRescue);
                        if (setupKept < nextStepCandidates.Count || nextStepCandidates.Count > beamWidth)
                        {
                            anyLossyTruncation = true;
                            if (setupKept < nextStepCandidates.Count)
                            {
                                RecordDroppedNodesFromPrune(
                                    CollectionsMarshal.AsSpan(nextStepCandidates),
                                    pruneOutBuf.AsSpan(0, setupKept),
                                    nodeArena,
                                    in hotPolicy,
                                    canTrackZeroPaidPrefix,
                                    canTrackPaidPrefix,
                                    ref keptNodeSet,
                                    ref boundLedger,
                                    maxPotionUses,
                                    maxOptionalPaidPotions);
                            }
                        }
                        stats.HitBeamLimit |= setupKept == beamWidth && nextStepCandidates.Count > setupKept;
                        for (int i = 0; i < setupKept; i++)
                            currentTurnFrontier.Add(pruneOutBuf[i]);
                        if (currentTurnFrontier.Count is >= 2 and <= HotBeamRetention.MaxTurnSetupProtectedGroups
                            && turnSetupEndedTurnNodes.Count == 0)
                        {
                            retention.SetTurnSetupGroups(rootNodeId, CollectionsMarshal.AsSpan(currentTurnFrontier), maxProtectedTurnLayer: 3);
                        }
                    }
                }
            }

            for (int turnLayer = 0; turnLayer < maxTurnsForPass && !stats.HardCapacityLimitReached; turnLayer++)
            {
                if ((currentTurnFrontier.Count == 0 && (turnLayer > 0 || turnSetupEndedTurnNodes.Count == 0)) || stopTargetReached)
                    break;
                if (lockedEndTurn == 0 && !disablePostVictoryTurnCap && HasExceededPostVictoryTurnCap(
                    hasVictory,
                    in bestVictoryKey,
                    passStartTurn + turnLayer,
                    in hotPolicy,
                    allowPaidOptionalPotions))
                {
                    horizonStopReason = SearchStopReason.PostVictoryTurnLimit;
                    break;
                }
                if (budget.IsCanceled)
                    budget.CancellationToken.ThrowIfCancellationRequested();
                if (budget.IsTakeoverRequested)
                    break;
                if (budget.IsTimeExpired)
                {
                    boundaryReason = SearchBoundaryReason.TimeLimit;
                    break;
                }
                if (budget.IsDeterministicStopTriggered)
                {
                    boundaryReason = budget.IsSafetyWatchdogTriggered
                        ? SearchBoundaryReason.TimeLimit
                        : SearchBoundaryReason.NodeLimit;
                    break;
                }
                if (stats.ExpandedParents >= maxNodesForPass)
                {
                    boundaryReason = SearchBoundaryReason.NodeLimit;
                    break;
                }
                if (currentTurnFrontier.Count > 0
                    && CheckDeterministicWaveBoundary(turnLayer, waveActionDepth: -3, hasRemainingWork: true, allowExtension: true))
                {
                    break;
                }

                searchedTurns = turnLayer + 1;
                lastTurnHitPerTurnNodeCap = false;
                int unexpandedParentCount = 0;
                activeFrontier.Clear();
                activeFrontier.AddRange(currentTurnFrontier);
                nextTurnCandidates.Clear();
                if (turnLayer == 0 && turnSetupEndedTurnNodes.Count > 0)
                {
                    nextTurnCandidates.AddRange(turnSetupEndedTurnNodes);
                    turnSetupEndedTurnNodes.Clear();
                }

                bool turnPreferPotionBuckets = preferPotionBuckets
                    && (minPaidPotionTurn <= 0 || passStartTurn + turnLayer >= minPaidPotionTurn);
                int remainingPassNodes = maxNodesForPass - stats.ExpandedParents;
                bool isBossDeepRescuePass = preferPotionBuckets
                    || allowDeathSaveRescue
                    || evalMode is HotEvalMode.Offense or HotEvalMode.DesperateRescue;
                int baseTurnShare = hotPolicy.IsBossEncounter
                    ? (isBossDeepRescuePass
                        ? Math.Max(beamWidth * 32, maxNodesForPass / 4)
                        : Math.Max(beamWidth * 24, maxNodesForPass / 8))
                    : Math.Max(beamWidth * 40, maxNodesForPass / 4);
                bool keepPostVictoryTurnCap = hasVictory
                    && (bestVictoryKey.ProjectedBattleHpLost > 0
                        || bestVictoryKey.StrategicHpDeficit > 0
                        || bestVictoryKey.OptionalPaidPotionCount > 0
                        || bestVictoryKey.DeathSaveUseCount > 0
                        || !IsCleanTheftRecovery(in bestVictoryKey, in hotPolicy)
                        || hotPolicy.HasPotentialGrowthUpside
                        || (hotPolicy.HasAnyStrategyTargets && !bestVictoryKey.AllStrategyTargetsSatisfied));
                int perTurnNodeCap = (hasVictory && !keepPostVictoryTurnCap)
                    ? remainingPassNodes
                    : Math.Min(remainingPassNodes, Math.Max(HotSearchConstants.MinimumTurnLayerExpandedNodes, baseTurnShare));
                // EndTurn probes draw from this turn's quota, leaving at least one normal expansion.
                int standPatReserve = Math.Min(StandPatTopK, Math.Min(perTurnNodeCap - 1, Math.Max(2, perTurnNodeCap / 8)));
                int expandedThisTurn = 0;

                for (int actionDepth = 0; actionDepth <= HotBeamRetention.MaxActionsPerTurn; actionDepth++)
                {
                    if (activeFrontier.Count == 0 || stopTargetReached)
                        break;
                    if (budget.IsCanceled)
                        budget.CancellationToken.ThrowIfCancellationRequested();
                    if (budget.IsTakeoverRequested)
                        break;
                    if (budget.IsTimeExpired)
                    {
                        boundaryReason = SearchBoundaryReason.TimeLimit;
                        break;
                    }

                    int allowedNodes = Math.Min(
                        maxNodesForPass - stats.ExpandedParents,
                        perTurnNodeCap - standPatReserve - expandedThisTurn);
                    if (allowedNodes <= 0)
                    {
                        if (stats.ExpandedParents >= maxNodesForPass)
                            boundaryReason = SearchBoundaryReason.NodeLimit;
                        else
                        {
                            lastTurnHitPerTurnNodeCap = true;
                            anyTurnHitPerTurnNodeCap = true;
                        }
                        break;
                    }

                    int waveCount = Math.Min(activeFrontier.Count, allowedNodes);
                    ReadOnlySpan<int> parents = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(activeFrontier);
                    if (waveCount < activeFrontier.Count)
                    {
                        ReadOnlySpan<int> tail = parents[waveCount..];
                        tail.CopyTo(unexpandedParents);
                        unexpandedParentCount = tail.Length;
                        lastTurnHitPerTurnNodeCap = true;
                        anyTurnHitPerTurnNodeCap = true;
                        anyLossyTruncation = true;
                    }

                    nextStepCandidates.Clear();
                    victories.Clear();

                    HotIncumbentBound frozenIncumbent = incumbent;
                    int wavePrunesBefore = stats.IncumbentPrunes;

                    bool canCompactBetweenBatches = true;
                    bool waveBestVictoryUpdated = false;
                    for (int offset = 0; offset < waveCount; offset += ParentBatchSize)
                    {
                        if (budget.IsTakeoverRequested)
                            break;
                        if (budget.IsTimeExpired)
                        {
                            boundaryReason = SearchBoundaryReason.TimeLimit;
                            break;
                        }

                        int count = Math.Min(ParentBatchSize, waveCount - offset);
                        long tStg = Stopwatch.GetTimestamp();
                        var batch = expander.StageWave(parents.Slice(offset, count), nodeArena, mainStateArena, rootBundle.Rules,
                            in hotPolicy, in evalLookup, rootPotionCosts, in waveConfig, in frozenIncumbent,
                            ref stats, budget.CancellationToken);
                        stats.StageWallTicks += Stopwatch.GetTimestamp() - tStg;
                        MergeWaveDroppedBounds(expander, canTrackZeroPaidPrefix, canTrackPaidPrefix, ref boundLedger);
                        if (canCompactBetweenBatches && ExceedsPackedBudget(mainStateArena, batch.Bytes))
                        {
                            PruneNextTurnCandidatesMidTurn(
                                nextTurnCandidates, nodeArena, retention, nextTurnPruneBuf!,
                                in hotPolicy, hasVictory, in bestVictoryKey,
                                beamWidth, earlyTurnBoundaryWidth, turnLayer, turnOffset, turnsWithoutProgress,
                                preferPotionBuckets, allowDeathSaveRescue, waterfallGiant,
                                triggerMultiplier: 4, minTrigger: 2048,
                                canTrackZeroPaidPrefix, canTrackPaidPrefix, ref keptNodeSet, ref boundLedger,
                                ref anyLossyTruncation, ref stats, maxPotionUses, maxOptionalPaidPotions);
                            ReadOnlySpan<int> bossTurnRoots = hotPolicy.IsBossEncounter
                                ? CollectionsMarshal.AsSpan(currentTurnFrontier) : default;
                            int bossSetupRoot = hotPolicy.IsBossEncounter && turnLayer == 0 ? rootNodeId : -1;
                            long bytesBefore = mainStateArena.TotalCommittedBytes;
                            long tCmp = Stopwatch.GetTimestamp();
                            if (CompactPackedStates(nodeArena, ref mainStateArena, ref compactStateArena, tt, expander,
                                ref stats, ref peakTranspositionCount, ref peakStandPatCacheCount,
                                parents[offset..waveCount], CollectionsMarshal.AsSpan(nextTurnCandidates), unexpandedParents[..unexpandedParentCount],
                                bossTurnRoots, bossSetupRoot, CollectionsMarshal.AsSpan(nextStepCandidates),
                                skipWithoutReclaim: true, preserveTt: true))
                            {
                                stats.BetweenBatchCompactions++;
                                long reclaimed = bytesBefore - mainStateArena.TotalCommittedBytes;
                                if (reclaimed < Math.Max(MainStateArenaPayloadBytes, bytesBefore / 8))
                                    canCompactBetweenBatches = false;
                            }
                            else
                            {
                                canCompactBetweenBatches = false;
                            }
                            stats.CompactWallTicks += Stopwatch.GetTimestamp() - tCmp;
                        }
                        long tCmt = Stopwatch.GetTimestamp();
                        expander.CommitWave(batch, mainStateArena, tt, disableTt, nextStepCandidates,
                            nextTurnCandidates, victories, ref bestFallbackId, ref bestFallbackKey, ref hasBestFallback, ref stats);
                        stats.CommitWallTicks += Stopwatch.GetTimestamp() - tCmt;
                        expandedThisTurn += count;
                        if (budget.HasDynamicStopConditions && victories.Count > 0)
                        {
                            bool batchUpdated = ProcessVictories(
                                victories,
                                nodeArena,
                                in hotPolicy,
                                rootPotionCosts,
                                in rootState,
                                rootBundle.Rules,
                                ref bestVictoryId,
                                ref bestVictoryKey,
                                ref hasVictory,
                                ref incumbent,
                                ref incumbentUpdates,
                                ref stopTargetReached, allowPaidOptionalPotions,
                                canCertifyTurn1BfsScore: false, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                                ref boundLedger, ref firstRoute, in stats,
                                evaluateStopTarget: false);
                            victories.Clear();
                            if (batchUpdated)
                            {
                                waveBestVictoryUpdated = true;
                                NotifyPassVictoryObserved(in hotPolicy);
                            }
                        }
                        if (stats.HardCapacityLimitReached)
                            break;
                    }

                    if (stats.IncumbentPrunes > wavePrunesBefore)
                    {
                        RecordPruneThreshold(
                            in frozenIncumbent, in hotPolicy, allowPaidOptionalPotions,
                            ref prunedZeroBound, ref prunedPaidBound);
                    }

                    stats.PeakNextTurnCandidates = Math.Max(stats.PeakNextTurnCandidates, nextTurnCandidates.Count);
                    if (victories.Count > 0 || waveBestVictoryUpdated)
                    {
                        bool canCertifyTurn1BfsScore = turnLayer == 0
                            && !checkpointSeed.HasValue
                            && boundaryReason == SearchBoundaryReason.None
                            && !anyLossyTruncation
                            && stats.BranchTruncations == 0
                            && stats.ActionLimitTruncations == 0
                            && stats.DuplicateCardsPruned == 0
                            && stats.NoOpPotionsPruned == 0
                            && stats.CapacityExceededDrops == 0
                            && stats.FingerprintOnlyTranspositionPrunes == 0
                            && stats.UnverifiedChoicePrunes == 0;
                        if (victories.Count > 0)
                        {
                            if (ProcessVictories(
                                victories,
                                nodeArena,
                                in hotPolicy,
                                rootPotionCosts,
                                in rootState,
                                rootBundle.Rules,
                                ref bestVictoryId,
                                ref bestVictoryKey,
                                ref hasVictory,
                                ref incumbent,
                                ref incumbentUpdates,
                                ref stopTargetReached, allowPaidOptionalPotions,
                                canCertifyTurn1BfsScore, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                                ref boundLedger, ref firstRoute, in stats))
                            {
                                NotifyPassVictoryObserved(in hotPolicy);
                            }
                        }
                        else
                        {
                            FinalizeUpdatedVictory(
                                in hotPolicy,
                                rootPotionCosts,
                                in rootState,
                                rootBundle.Rules,
                                bestVictoryId,
                                in bestVictoryKey,
                                ref stopTargetReached,
                                allowPaidOptionalPotions,
                                canCertifyTurn1BfsScore,
                                passCoversZeroPaid,
                                passCoversPaid,
                                disableUpperBoundEarlyStop,
                                ref boundLedger,
                                ref firstRoute,
                                in stats);
                        }
                    }

                    if (stopTargetReached || budget.IsTakeoverRequested)
                        break;

                    if (livePreview != null && !checkpointSeed.HasValue && hasVictory)
                    {
                        if (livePreview.TryPromoteFromArena(
                            nodeArena,
                            bestVictoryId,
                            won: true,
                            completedOngoing: false,
                            completedTurn: -1,
                            onlyDeathRoutes: false,
                            boundaryReason: SearchBoundaryReason.None,
                            in stats,
                            tt,
                            totalExpandedNow: reviewedOffset + stats.ExpandedParents,
                            totalTransitionsNow: totalTransitionsOffset + stats.Transitions,
                            totalChoicesNow: totalChoicesOffset + stats.ChoiceBranches,
                            totalAllocatedNow: totalAllocatedOffset + stats.WorkerAllocatedBytes,
                            forceImmediate: false))
                        {
                            lastProgressReportMs = budget.ElapsedMilliseconds;
                            livePreview.PublishProgress(
                                currentTurn: passStartTurn + turnLayer,
                                completedTurnLayers: turnLayer + turnOffset,
                                playDepth: actionDepth + 1,
                                expandedNodes: stats.ExpandedParents,
                                reviewedWorldlines: reviewedOffset + stats.ExpandedParents,
                                maxNodes: maxNodesForPass,
                                frontierNodes: activeFrontier.Count,
                                endedNodes: nextTurnCandidates.Count,
                                phaseLabel: phaseLabel,
                                phaseKind: phaseKind,
                                phaseFocusTurn: phaseFocusTurn,
                                requestBudgetMs: (int)Math.Min(int.MaxValue, budget.SoftTimeBudgetMilliseconds),
                                fallbackInterim: null,
                                force: true,
                                passIndex: passIndex,
                                transpositionPrunes: totalTtPrunesOffset + stats.TranspositionPrunes,
                                activeTranspositionEntries: tt.ActiveEntryCount);
                        }
                    }

                    if (firstRoute != null && nextTurnCandidates.Count > 0)
                    {
                        int previewId = -1, previewTurn = -1;
                        bool hasPreview = false;
                        HotRouteKey previewKey = default;
                        UpdateBestCompletedTurnOngoing(nextTurnCandidates, nodeArena, in hotPolicy,
                            ref previewId, ref previewKey, ref previewTurn, ref hasPreview);
                        if (hasPreview)
                        {
                            firstRoute(previewId, in previewKey, in stats);
                            firstRoute = null;
                        }
                    }

                    UpdateBestOngoing(nextStepCandidates, nodeArena, in hotPolicy, ref bestMidTurnOngoingId, ref bestMidTurnOngoingKey, ref hasMidTurnOngoing);
                    if (stats.HardCapacityLimitReached || boundaryReason == SearchBoundaryReason.TimeLimit)
                        break;

                    bool hasNextActionWave = nextStepCandidates.Count > 0
                        && actionDepth < HotBeamRetention.MaxActionsPerTurn
                        && stats.ExpandedParents < maxNodesForPass
                        && expandedThisTurn < perTurnNodeCap - standPatReserve;
                    if (CheckDeterministicWaveBoundary(
                        turnLayer,
                        actionDepth,
                        hasRemainingWork: nextStepCandidates.Count > 0 || nextTurnCandidates.Count > 0 || unexpandedParentCount > 0,
                        allowExtension: hasNextActionWave))
                    {
                        break;
                    }

                    if (nextStepCandidates.Count == 0)
                    {
                        activeFrontier.Clear();
                        break;
                    }
                    if (budget.IsExtendedAndWon)
                    {
                        boundaryReason = SearchBoundaryReason.TimeLimit;
                        break;
                    }

                    bool keepEarlyMidTurnWidth = turnLayer <= 2
                        && KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy);
                    int effectiveMidTurnWidth = keepEarlyMidTurnWidth
                        ? earlyMidTurnWidth
                        : beamWidth;

                    long tPm = Stopwatch.GetTimestamp();
                    int kept = retention.PruneLayer(
                        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nextStepCandidates),
                        nodeArena,
                        effectiveMidTurnWidth,
                        pruneOutBuf.AsSpan(0, effectiveMidTurnWidth),
                        in hotPolicy,
                        isTurnBoundary: false,
                        preferPotionBuckets: turnPreferPotionBuckets,
                        useRolloutScores: false,
                        turnLayer: turnLayer,
                        allowDeathSaveRescue: allowDeathSaveRescue);
                    stats.PruneMidWallTicks += Stopwatch.GetTimestamp() - tPm;
                    if (kept < nextStepCandidates.Count || nextStepCandidates.Count > effectiveMidTurnWidth)
                    {
                        anyLossyTruncation = true;
                        if (kept < nextStepCandidates.Count)
                        {
                            RecordDroppedNodesFromPrune(
                                CollectionsMarshal.AsSpan(nextStepCandidates),
                                pruneOutBuf.AsSpan(0, kept),
                                nodeArena,
                                in hotPolicy,
                                canTrackZeroPaidPrefix,
                                canTrackPaidPrefix,
                                ref keptNodeSet,
                                ref boundLedger,
                                maxPotionUses,
                                maxOptionalPaidPotions);
                        }
                    }
                    stats.HitBeamLimit |= kept == effectiveMidTurnWidth && nextStepCandidates.Count > kept;

                    activeFrontier.Clear();
                    for (int i = 0; i < kept; i++)
                        activeFrontier.Add(pruneOutBuf[i]);

                    if (mainStateArena.TotalCommittedBytes >= PackedStateCompactionThreshold)
                    {
                        PruneNextTurnCandidatesMidTurn(
                            nextTurnCandidates, nodeArena, retention, nextTurnPruneBuf!,
                            in hotPolicy, hasVictory, in bestVictoryKey,
                            beamWidth, earlyTurnBoundaryWidth, turnLayer, turnOffset, turnsWithoutProgress,
                            preferPotionBuckets, allowDeathSaveRescue, waterfallGiant,
                            triggerMultiplier: 4, minTrigger: 2048,
                            canTrackZeroPaidPrefix, canTrackPaidPrefix, ref keptNodeSet, ref boundLedger,
                            ref anyLossyTruncation, ref stats, maxPotionUses, maxOptionalPaidPotions);
                        long tCmpMid = Stopwatch.GetTimestamp();
                        if (CompactPackedStates(nodeArena, ref mainStateArena, ref compactStateArena, tt, expander,
                            ref stats, ref peakTranspositionCount, ref peakStandPatCacheCount,
                            CollectionsMarshal.AsSpan(activeFrontier), CollectionsMarshal.AsSpan(nextTurnCandidates),
                            unexpandedParents[..unexpandedParentCount],
                            hotPolicy.IsBossEncounter ? CollectionsMarshal.AsSpan(currentTurnFrontier) : default,
                            hotPolicy.IsBossEncounter && turnLayer == 0 ? rootNodeId : -1,
                            skipWithoutReclaim: true, preserveTt: true))
                        {
                            stats.MidTurnCompactions++;
                        }
                        stats.CompactWallTicks += Stopwatch.GetTimestamp() - tCmpMid;
                    }
                    else
                    {
                        PruneNextTurnCandidatesMidTurn(
                            nextTurnCandidates, nodeArena, retention, nextTurnPruneBuf!,
                            in hotPolicy, hasVictory, in bestVictoryKey,
                            beamWidth, earlyTurnBoundaryWidth, turnLayer, turnOffset, turnsWithoutProgress,
                            preferPotionBuckets, allowDeathSaveRescue, waterfallGiant,
                            triggerMultiplier: 8, minTrigger: 4096,
                            canTrackZeroPaidPrefix, canTrackPaidPrefix, ref keptNodeSet, ref boundLedger,
                            ref anyLossyTruncation, ref stats, maxPotionUses, maxOptionalPaidPotions);
                    }

                    long progressIntervalMs = livePreview != null
                        ? HotSearchConstants.ProgressScalarIntervalMilliseconds
                        : HotSearchConstants.ProgressUiIntervalMilliseconds;
                    bool forceExtensionPublish = livePreview != null && livePreview.HasUnpublishedExtension;
                    if (progressCallback != null
                        && (forceExtensionPublish || budget.ElapsedMilliseconds - lastProgressReportMs >= progressIntervalMs))
                    {
                        lastProgressReportMs = budget.ElapsedMilliseconds;
                        SolverInterimResult? interim = hasVictory
                            ? HotRouteQuality.ToInterimResult(in bestVictoryKey, in hotPolicy)
                            : (hasCompletedTurnOngoing
                                ? HotRouteQuality.ToInterimResult(in bestCompletedTurnOngoingKey, in hotPolicy)
                                : (hasBestFallback
                                    ? HotRouteQuality.ToInterimResult(in bestFallbackKey, in hotPolicy)
                                    : (hasMidTurnOngoing
                                        ? HotRouteQuality.ToInterimResult(in bestMidTurnOngoingKey, in hotPolicy)
                                        : null)));
                        if (livePreview != null)
                        {
                            if (!checkpointSeed.HasValue)
                            {
                                long totalExpandedNow = reviewedOffset + stats.ExpandedParents;
                                long totalTransitionsNow = totalTransitionsOffset + stats.Transitions;
                                long totalChoicesNow = totalChoicesOffset + stats.ChoiceBranches;
                                long totalAllocatedNow = totalAllocatedOffset + stats.WorkerAllocatedBytes;
                                if (hasVictory)
                                {
                                    livePreview.TryPromoteFromArena(
                                        nodeArena, bestVictoryId, won: true, completedOngoing: false, completedTurn: -1,
                                        onlyDeathRoutes: false, boundaryReason: SearchBoundaryReason.None, in stats, tt,
                                        totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                                }
                                else if (hasCompletedTurnOngoing)
                                {
                                    livePreview.TryPromoteFromArena(
                                        nodeArena, bestCompletedTurnOngoingId, won: false, completedOngoing: true,
                                        completedTurn: bestCompletedTurnOngoingTurn, onlyDeathRoutes: false,
                                        boundaryReason: SearchBoundaryReason.TurnLimit, in stats, tt,
                                        totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                                }
                                else if (nextTurnCandidates.Count > 0
                                    && (!livePreview.HasBest || livePreview.IsMaterializeDue(lastProgressReportMs))
                                    && FindBestCompletedTurnOngoingReadOnly(nextTurnCandidates, nodeArena, in hotPolicy, out int candId, out int candTurn))
                                {
                                    livePreview.TryPromoteFromArena(
                                        nodeArena, candId, won: false, completedOngoing: true,
                                        completedTurn: candTurn, onlyDeathRoutes: false,
                                        boundaryReason: SearchBoundaryReason.TurnLimit, in stats, tt,
                                        totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                                }
                                else if (turnLayer >= 1 && hasBestFallback)
                                {
                                    livePreview.TryPromoteFromArena(
                                        nodeArena, bestFallbackId, won: false, completedOngoing: false, completedTurn: -1,
                                        onlyDeathRoutes: !bestFallbackKey.Survives,
                                        boundaryReason: bestFallbackKey.IsEventDefeat ? SearchBoundaryReason.EventDefeat : SearchBoundaryReason.None,
                                        in stats, tt, totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                                }
                            }
                            livePreview.PublishProgress(
                                currentTurn: passStartTurn + turnLayer,
                                completedTurnLayers: turnLayer + turnOffset,
                                playDepth: actionDepth + 1,
                                expandedNodes: stats.ExpandedParents,
                                reviewedWorldlines: reviewedOffset + stats.ExpandedParents,
                                maxNodes: maxNodesForPass,
                                frontierNodes: activeFrontier.Count,
                                endedNodes: nextTurnCandidates.Count,
                                phaseLabel: phaseLabel,
                                phaseKind: phaseKind,
                                phaseFocusTurn: phaseFocusTurn,
                                requestBudgetMs: (int)Math.Min(int.MaxValue, budget.SoftTimeBudgetMilliseconds),
                                fallbackInterim: interim,
                                force: forceExtensionPublish,
                                passIndex: passIndex,
                                transpositionPrunes: totalTtPrunesOffset + stats.TranspositionPrunes,
                                activeTranspositionEntries: tt.ActiveEntryCount);
                        }
                        else
                        {
                            long effBudgetMs = budget.EffectiveSoftBudgetMilliseconds;
                            progressCallback(new SolverProgress(
                                StartTurnNumber: hotPolicy.StartTurnNumber,
                                CurrentTurnNumber: passStartTurn + turnLayer,
                                CompletedTurnLayers: turnLayer + turnOffset,
                                PlayDepth: actionDepth + 1,
                                ExpandedNodes: stats.ExpandedParents,
                                ReviewedWorldlines: reviewedOffset + stats.ExpandedParents,
                                MaxNodes: maxNodesForPass,
                                FrontierNodes: activeFrontier.Count,
                                EndedNodes: nextTurnCandidates.Count,
                                ElapsedMilliseconds: budget.ElapsedMilliseconds,
                                Phase: phaseLabel,
                                CurrentBestResult: interim,
                                RequestBudgetMilliseconds: (int)Math.Min(int.MaxValue, effBudgetMs),
                                PhaseKind: phaseKind,
                                PhaseFocusTurn: phaseFocusTurn)
                            {
                                PassIndex = passIndex,
                                BaseBudgetMilliseconds = budget.BaseSoftBudgetMilliseconds,
                                MaxExtendedBudgetMilliseconds = budget.MaxExtendedBudgetMilliseconds,
                                EffectiveBudgetMilliseconds = effBudgetMs,
                                IsExtended = budget.IsExtended,
                                EffectiveDop = hotPolicy.MaxDegreeOfParallelism,
                                TranspositionPrunes = totalTtPrunesOffset + stats.TranspositionPrunes,
                                ActiveTranspositionEntries = tt.ActiveEntryCount,
                            });
                        }
                    }
                }

                if (budget.IsTakeoverRequested)
                    break;

                if (activeFrontier.Count > 0 && !stopTargetReached && boundaryReason == SearchBoundaryReason.None)
                    anyLossyTruncation = true;

                int effectiveTurnBoundaryWidth = (turnLayer <= 2
                    && KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy))
                    ? earlyTurnBoundaryWidth
                    : beamWidth;
                bool timeExpiredAtBoundary = !stats.HardCapacityLimitReached && budget.IsTimeExpired;
                bool detStoppedAtBoundary = !stats.HardCapacityLimitReached && budget.IsDeterministicStopTriggered;
                bool hasStandPatCandidates = activeFrontier.Count > 0 || unexpandedParentCount > 0;
                if (timeExpiredAtBoundary && !stopTargetReached && (hasStandPatCandidates || nextTurnCandidates.Count > 0))
                    boundaryReason = SearchBoundaryReason.TimeLimit;
                else if (detStoppedAtBoundary && !stopTargetReached && boundaryReason == SearchBoundaryReason.None
                    && (hasStandPatCandidates || nextTurnCandidates.Count > 0))
                {
                    boundaryReason = budget.IsSafetyWatchdogTriggered
                        ? SearchBoundaryReason.TimeLimit
                        : SearchBoundaryReason.NodeLimit;
                }
                bool closeCappedTurn = lastTurnHitPerTurnNodeCap && standPatReserve > 0 && !timeExpiredAtBoundary && !detStoppedAtBoundary;
                if (!stopTargetReached
                    && !stats.HardCapacityLimitReached
                    && hasStandPatCandidates
                    && !budget.IsCanceled
                    && !timeExpiredAtBoundary
                    && !detStoppedAtBoundary
                    && (closeCappedTurn || nextTurnCandidates.Count < effectiveTurnBoundaryWidth))
                {
                    int standPatLimit = closeCappedTurn ? standPatReserve : StandPatTopK;
                    Span<int> standPatCandidates = standPatBuf[..standPatLimit];
                    int parentQuota = Math.Min(unexpandedParentCount, Math.Max(standPatLimit / 2, standPatLimit - activeFrontier.Count));
                    int standPatCount = SelectStandPatCandidatesPerBucket(
                        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(activeFrontier),
                        nodeArena,
                        in hotPolicy,
                        turnPreferPotionBuckets,
                        standPatCandidates[..(standPatLimit - parentQuota)], retention.BaseScoreOnly);
                    standPatCount += SelectStandPatCandidatesPerBucket(
                        unexpandedParents[..unexpandedParentCount], nodeArena, in hotPolicy, turnPreferPotionBuckets,
                        standPatCandidates[standPatCount..], retention.BaseScoreOnly);

                    // RunStandPatBatch adds zero committed parents; only closeCappedTurn (StageWave+CommitWave) commits parents.
                    if (standPatCount > 0
                        && !CheckDeterministicWaveBoundary(
                            turnLayer,
                            waveActionDepth: -4,
                            hasRemainingWork: true,
                            allowExtension: closeCappedTurn))
                    {
                        victories.Clear();
                        long tSp = Stopwatch.GetTimestamp();
                        if (closeCappedTurn)
                        {
                            HotIncumbentBound standPatFrozenIncumbent = incumbent;
                            int standPatPrunesBefore = stats.IncumbentPrunes;
                            nextStepCandidates.Clear();
                            var batch = expander.StageWave(standPatCandidates[..standPatCount], nodeArena, mainStateArena,
                                rootBundle.Rules, in hotPolicy, in evalLookup, rootPotionCosts, in standPatConfig, in standPatFrozenIncumbent,
                                ref stats, budget.CancellationToken);
                            MergeWaveDroppedBounds(expander, canTrackZeroPaidPrefix, canTrackPaidPrefix, ref boundLedger);
                            expander.CommitWave(batch, mainStateArena, tt, disableTt, nextStepCandidates,
                                nextTurnCandidates, victories, ref bestFallbackId, ref bestFallbackKey, ref hasBestFallback, ref stats);
                            if (stats.IncumbentPrunes > standPatPrunesBefore)
                            {
                                RecordPruneThreshold(
                                    in standPatFrozenIncumbent, in hotPolicy, allowPaidOptionalPotions,
                                    ref prunedZeroBound, ref prunedPaidBound);
                            }
                        }
                        else
                        {
                            expander.RunStandPatBatch(
                                standPatCandidates[..standPatCount], nodeArena, mainStateArena, rootBundle.Rules,
                                in hotPolicy, in evalLookup, evalMode, nextTurnCandidates, victories,
                                ref bestFallbackId, ref bestFallbackKey, ref hasBestFallback, ref stats,
                                budget.CancellationToken, maxPotionUses, tt: tt, disableTranspositionPruning: disableTt,
                                enableStructuralDedup: enableStructuralDedup,
                                computeStructSigs: enableEnhancedRetention,
                                relaxRunEndingOngoingHp: relaxRunEndingOngoingHp,
                                maxOptionalPaidPotions: maxOptionalPaidPotions);
                        }
                        stats.StandPatWallTicks += Stopwatch.GetTimestamp() - tSp;

                        stats.PeakNextTurnCandidates = Math.Max(stats.PeakNextTurnCandidates, nextTurnCandidates.Count);
                        ProcessVictories(
                            victories,
                            nodeArena,
                            in hotPolicy,
                            rootPotionCosts,
                            in rootState,
                            rootBundle.Rules,
                            ref bestVictoryId,
                            ref bestVictoryKey,
                            ref hasVictory,
                            ref incumbent,
                            ref incumbentUpdates,
                            ref stopTargetReached, allowPaidOptionalPotions,
                            canCertifyTurn1BfsScore: false, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                            ref boundLedger, ref firstRoute, in stats);
                        NotifyPassVictoryObserved(in hotPolicy);
                        if (!stopTargetReached && !stats.HardCapacityLimitReached && boundaryReason == SearchBoundaryReason.None)
                        {
                            _ = CheckDeterministicWaveBoundary(
                                turnLayer,
                                waveActionDepth: -1,
                                hasRemainingWork: nextTurnCandidates.Count > 0,
                                allowExtension: false);
                        }
                    }
                }

                // Commit completed-turn ongoing nodes AFTER both actionDepth and StandPat finish for this turn layer.
                // Keeping completed-turn nodes strictly separate from mid-turn nextStepCandidates ensures non-victory
                // fallback routes always end cleanly with EndTurn (never truncating mid-turn before enemy attacks).
                // If a deeper turn layer was cut short mid-turn by TimeLimit/NodeLimit while an earlier turn layer
                // already completed cleanly, retain that earlier fully-explored completed-turn plan.
                bool turnLayerCompleted = !stopTargetReached && !stats.HardCapacityLimitReached
                    && boundaryReason is not (SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit);
                if (turnLayer == 0 && !checkpointSeed.HasValue && nextTurnCandidates.Count > 0)
                {
                    for (int i = 0; i < nextTurnCandidates.Count; i++)
                    {
                        int nid = nextTurnCandidates[i];
                        ref readonly HotSearchNode cn = ref nodeArena.GetRef(nid);
                        if ((cn.Flags & HotNodeFlags.TookExtraTurn) != 0 && cn.PlayerHp > 0 && !cn.IsTerminal
                            && (bestExtraTurnT1NodeId < 0
                                || cn.Score > bestExtraTurnT1Score
                                || (cn.Score == bestExtraTurnT1Score
                                    && (cn.Hash.Lo < bestExtraTurnT1HashLo
                                        || (cn.Hash.Lo == bestExtraTurnT1HashLo && cn.Hash.Hi < bestExtraTurnT1HashHi)))))
                        {
                            bestExtraTurnT1NodeId = nid;
                            bestExtraTurnT1Score = cn.Score;
                            bestExtraTurnT1HashLo = cn.Hash.Lo;
                            bestExtraTurnT1HashHi = cn.Hash.Hi;
                        }
                    }

                    if (turn1Tabu.IsActive && nextTurnCandidates.Count > 1)
                    {
                        int nonTabuCount = 0;
                        for (int i = 0; i < nextTurnCandidates.Count; i++)
                        {
                            ref readonly HotSearchNode cn = ref nodeArena.GetRef(nextTurnCandidates[i]);
                            ReadOnlySpan<byte> packed = cn.StateHandle.Length > 0 ? mainStateArena.GetSpan(cn.StateHandle) : default;
                            if (!turn1Tabu.IsStrongTabu(in cn, packed))
                                nonTabuCount++;
                        }

                        if (nonTabuCount > 0 && nonTabuCount < nextTurnCandidates.Count)
                        {
                            int w = 0;
                            for (int i = 0; i < nextTurnCandidates.Count; i++)
                            {
                                int nid = nextTurnCandidates[i];
                                ref readonly HotSearchNode cn = ref nodeArena.GetRef(nid);
                                ReadOnlySpan<byte> packed = cn.StateHandle.Length > 0 ? mainStateArena.GetSpan(cn.StateHandle) : default;
                                if (!turn1Tabu.IsStrongTabu(in cn, packed))
                                    nextTurnCandidates[w++] = nid;
                            }
                            nextTurnCandidates.RemoveRange(w, nextTurnCandidates.Count - w);
                            anyLossyTruncation = true;
                        }
                        else if (nonTabuCount == 0)
                        {
                            int exactKeep = 0;
                            for (int i = 0; i < nextTurnCandidates.Count; i++)
                            {
                                ref readonly HotSearchNode cn = ref nodeArena.GetRef(nextTurnCandidates[i]);
                                ReadOnlySpan<byte> packed = cn.StateHandle.Length > 0 ? mainStateArena.GetSpan(cn.StateHandle) : default;
                                if (!turn1Tabu.IsExactTabu(in cn, packed))
                                    exactKeep++;
                            }
                            if (exactKeep > 0 && exactKeep < nextTurnCandidates.Count)
                            {
                                int w = 0;
                                for (int i = 0; i < nextTurnCandidates.Count; i++)
                                {
                                    int nid = nextTurnCandidates[i];
                                    ref readonly HotSearchNode cn = ref nodeArena.GetRef(nid);
                                    ReadOnlySpan<byte> packed = cn.StateHandle.Length > 0 ? mainStateArena.GetSpan(cn.StateHandle) : default;
                                    if (!turn1Tabu.IsExactTabu(in cn, packed))
                                        nextTurnCandidates[w++] = nid;
                                }
                                nextTurnCandidates.RemoveRange(w, nextTurnCandidates.Count - w);
                                anyLossyTruncation = true;
                            }
                        }
                    }
                }
                if ((turnLayerCompleted || !hasCompletedTurnOngoing) && nextTurnCandidates.Count > 0)
                {
                    UpdateBestCompletedTurnOngoing(
                        nextTurnCandidates,
                        nodeArena,
                        in hotPolicy,
                        ref bestCompletedTurnOngoingId,
                        ref bestCompletedTurnOngoingKey,
                        ref bestCompletedTurnOngoingTurn,
                        ref hasCompletedTurnOngoing);
                }

                if (firstRoute != null && hasCompletedTurnOngoing)
                {
                    firstRoute(bestCompletedTurnOngoingId, in bestCompletedTurnOngoingKey, in stats);
                    firstRoute = null;
                }

                if (livePreview != null && !checkpointSeed.HasValue && !budget.IsTakeoverRequested)
                {
                    long totalExpandedNow = reviewedOffset + stats.ExpandedParents;
                    long totalTransitionsNow = totalTransitionsOffset + stats.Transitions;
                    long totalChoicesNow = totalChoicesOffset + stats.ChoiceBranches;
                    long totalAllocatedNow = totalAllocatedOffset + stats.WorkerAllocatedBytes;
                    bool promotedBoundary = false;
                    if (hasVictory)
                    {
                        promotedBoundary = livePreview.TryPromoteFromArena(
                            nodeArena, bestVictoryId, won: true, completedOngoing: false, completedTurn: -1,
                            onlyDeathRoutes: false, boundaryReason: SearchBoundaryReason.None, in stats, tt,
                            totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                    }
                    else if (hasCompletedTurnOngoing)
                    {
                        promotedBoundary = livePreview.TryPromoteFromArena(
                            nodeArena, bestCompletedTurnOngoingId, won: false, completedOngoing: true,
                            completedTurn: bestCompletedTurnOngoingTurn, onlyDeathRoutes: false,
                            boundaryReason: SearchBoundaryReason.TurnLimit, in stats, tt,
                            totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                    }
                    else if (nextTurnCandidates.Count == 0 && hasBestFallback)
                    {
                        promotedBoundary = livePreview.TryPromoteFromArena(
                            nodeArena, bestFallbackId, won: false, completedOngoing: false, completedTurn: -1,
                            onlyDeathRoutes: !bestFallbackKey.Survives,
                            boundaryReason: bestFallbackKey.IsEventDefeat ? SearchBoundaryReason.EventDefeat : SearchBoundaryReason.None,
                            in stats, tt, totalExpandedNow, totalTransitionsNow, totalChoicesNow, totalAllocatedNow, forceImmediate: false);
                    }
                    if (promotedBoundary)
                    {
                        lastProgressReportMs = budget.ElapsedMilliseconds;
                        livePreview.PublishProgress(
                            currentTurn: passStartTurn + turnLayer,
                            completedTurnLayers: turnLayer + 1 + turnOffset,
                            playDepth: 0,
                            expandedNodes: stats.ExpandedParents,
                            reviewedWorldlines: totalExpandedNow,
                            maxNodes: maxNodesForPass,
                            frontierNodes: nextTurnCandidates.Count,
                            endedNodes: nextTurnCandidates.Count,
                            phaseLabel: phaseLabel,
                            phaseKind: phaseKind,
                            phaseFocusTurn: phaseFocusTurn,
                            requestBudgetMs: (int)Math.Min(int.MaxValue, budget.SoftTimeBudgetMilliseconds),
                            fallbackInterim: null,
                            force: true,
                            passIndex: passIndex,
                            transpositionPrunes: totalTtPrunesOffset + stats.TranspositionPrunes,
                            activeTranspositionEntries: tt.ActiveEntryCount);
                    }
                }

                if (stopTargetReached || budget.IsTakeoverRequested || stats.HardCapacityLimitReached
                    || boundaryReason is SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit)
                    break;

                if (activeFrontier.Count > 0)
                {
                    RecordDroppedNodeSlice(
                        CollectionsMarshal.AsSpan(activeFrontier),
                        nodeArena,
                        in hotPolicy,
                        canTrackZeroPaidPrefix,
                        canTrackPaidPrefix,
                        ref boundLedger,
                        maxPotionUses,
                        maxOptionalPaidPotions);
                }
                if (unexpandedParentCount > 0)
                {
                    RecordDroppedNodeSlice(
                        unexpandedParents[..unexpandedParentCount],
                        nodeArena,
                        in hotPolicy,
                        canTrackZeroPaidPrefix,
                        canTrackPaidPrefix,
                        ref boundLedger,
                        maxPotionUses,
                        maxOptionalPaidPotions);
                }

                // L2 + Opt #2: Three-set (open ∪ dropped ∪ pruned ∪ terminal wins) upper-bound extraction BEFORE
                // nextTurnCandidates exhaustion break, PostVictoryTurnLimit, turn-boundary rollouts, and PruneLayer!
                // Any dangerous untracked truncation (DuplicateCardsPruned, NoOpPotionsPruned, CapacityExceededDrops,
                // FingerprintOnlyTranspositionPrunes, UnverifiedChoicePrunes) poisons dropped bounds to Unbounded.
                bool hasDangerousTruncation = stats.HardCapacityLimitReached
                    || stats.CapacityExceededDrops > 0
                    || stats.DuplicateCardsPruned > 0
                    || stats.NoOpPotionsPruned > 0
                    || stats.FingerprintOnlyTranspositionPrunes > 0
                    || stats.UnverifiedChoicePrunes > 0;
                if (hasDangerousTruncation)
                {
                    boundLedger.DroppedZeroPaidBound = HotTrackUpperBound.Unbounded;
                    boundLedger.DroppedPaidBound = HotTrackUpperBound.Unbounded;
                    boundLedger.DroppedAnyUnprovenWin = true;
                    canTrackUpperBounds = false;
                }

                bool layerUpperBoundValidNow = canTrackUpperBounds
                    && !hasDangerousTruncation
                    && boundaryReason == SearchBoundaryReason.None
                    && !budget.IsTakeoverRequested;

                if (layerUpperBoundValidNow)
                {
                    bool zeroAllBounded = false;
                    HotTrackUpperBound remainingZeroBound = HotTrackUpperBound.Unbounded;
                    if (canTrackZeroPaidPrefix)
                    {
                        HotTrackUpperBound remZero = stats.IncumbentPrunes > 0
                            ? HotTrackUpperBound.UnionOf(in boundLedger.DroppedZeroPaidBound, in prunedZeroBound)
                            : boundLedger.DroppedZeroPaidBound;

                        bool allBounded = remZero.IsBounded;
                        if (allBounded)
                        {
                            for (int i = 0; i < nextTurnCandidates.Count; i++)
                            {
                                ref readonly HotSearchNode n = ref nodeArena.GetRef(nextTurnCandidates[i]);
                                HotTrackUpperBound nodeBound = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                                    in n,
                                    in hotPolicy,
                                    maxPotionUses,
                                    maxOptionalPaidPotions);
                                if (!nodeBound.IsBounded)
                                {
                                    allBounded = false;
                                    break;
                                }
                                if (!nodeBound.IsDead)
                                {
                                    nodeBound = expander.RefineL2FrontierNodeBound(
                                        in n,
                                        mainStateArena,
                                        rootBundle.Rules,
                                        in hotPolicy,
                                        in nodeBound,
                                        allowPaidInContinuation: false,
                                        allowFreeInContinuation: allowZeroCostOptionalPotions,
                                        allowForcedInContinuation: allowForcedPotions,
                                        paidTrackRequiresSpend: false,
                                        maxPotionUses: maxPotionUses,
                                        nodeNetPotionCostCenti: 0,
                                        ref stats,
                                        maxOptionalPaidPotions: maxOptionalPaidPotions);
                                    if (!nodeBound.IsDead)
                                        remZero = HotTrackUpperBound.UnionOf(in remZero, in nodeBound);
                                }
                            }
                        }

                        if (allBounded)
                        {
                            zeroAllBounded = true;
                            remainingZeroBound = remZero;
                            HotTrackUpperBound fullZeroLayer = HotTrackUpperBound.UnionOf(
                                in boundLedger.BestZeroPaidWinBound, in remZero);
                            boundLedger.ZeroPaidUpperBound = boundLedger.ZeroPaidUpperBound.TighterOf(in fullZeroLayer);
                        }
                    }

                    bool paidAllBounded = false;
                    HotTrackUpperBound remainingPaidBound = HotTrackUpperBound.Unbounded;
                    if (canTrackPaidPrefix)
                    {
                        HotTrackUpperBound remPaid = stats.IncumbentPrunes > 0
                            ? HotTrackUpperBound.UnionOf(in boundLedger.DroppedPaidBound, in prunedPaidBound)
                            : boundLedger.DroppedPaidBound;

                        bool allBounded = remPaid.IsBounded;
                        if (allBounded)
                        {
                            for (int i = 0; i < nextTurnCandidates.Count; i++)
                            {
                                ref readonly HotSearchNode n = ref nodeArena.GetRef(nextTurnCandidates[i]);
                                HotTrackUpperBound nodeBound = HotEconomicUpperBounds.ComputePaidTrackNodeBound(
                                    in n,
                                    in hotPolicy,
                                    maxPotionUses,
                                    maxOptionalPaidPotions);
                                if (!nodeBound.IsBounded)
                                {
                                    allBounded = false;
                                    break;
                                }
                                if (!nodeBound.IsDead)
                                {
                                    int nodeNetPotionCost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                                        n.PotionStrategicCost, n.OptionalPaidPotionCount, in hotPolicy);
                                    nodeBound = expander.RefineL2FrontierNodeBound(
                                        in n,
                                        mainStateArena,
                                        rootBundle.Rules,
                                        in hotPolicy,
                                        in nodeBound,
                                        allowPaidInContinuation: allowPaidOptionalPotions,
                                        allowFreeInContinuation: allowZeroCostOptionalPotions,
                                        allowForcedInContinuation: allowForcedPotions,
                                        paidTrackRequiresSpend: n.OptionalPaidPotionCount == 0,
                                        maxPotionUses: maxPotionUses,
                                        nodeNetPotionCostCenti: nodeNetPotionCost,
                                        ref stats,
                                        maxOptionalPaidPotions: maxOptionalPaidPotions);
                                    if (!nodeBound.IsDead)
                                        remPaid = HotTrackUpperBound.UnionOf(in remPaid, in nodeBound);
                                }
                            }
                        }

                        if (allBounded)
                        {
                            paidAllBounded = true;
                            remainingPaidBound = remPaid;
                            HotTrackUpperBound fullPaidLayer = HotTrackUpperBound.UnionOf(
                                in boundLedger.BestPaidWinBound, in remPaid);
                            boundLedger.PaidUpperBound = boundLedger.PaidUpperBound.TighterOf(in fullPaidLayer);
                        }
                    }

                    // P0-4 + Opt #2: Certify optimality over ALL remaining unexpanded, dropped, and pruned nodes
                    // (nextTurnCandidates are at Turn >= t+1, dropped nodes carry sound full-comparator upper bounds,
                    // while all wins found on Turns <= t were already compared via exact HotRouteQuality.Compare!).
                    HotTrackUpperBound effectiveRemainingZero = zeroAllBounded
                        ? remainingZeroBound.TighterOf(in boundLedger.ZeroPaidUpperBound)
                        : boundLedger.ZeroPaidUpperBound;
                    HotTrackUpperBound effectiveRemainingPaid = paidAllBounded
                        ? remainingPaidBound.TighterOf(in boundLedger.PaidUpperBound)
                        : boundLedger.PaidUpperBound;

                    if (hasVictory
                        && HotEconomicUpperBounds.CannotBeat(in effectiveRemainingZero, in bestVictoryKey, in hotPolicy, allowScoreTie: false)
                        && HotEconomicUpperBounds.CannotBeat(in effectiveRemainingPaid, in bestVictoryKey, in hotPolicy, allowScoreTie: false))
                    {
                        stopTargetReached = true;
                        boundLedger.CertifiedByUpperBound = true;
                        break;
                    }

                    if (!allowPaidOptionalPotions
                        && hasVictory
                        && canTrackZeroPaidPrefix
                        && HotEconomicUpperBounds.CannotBeat(in effectiveRemainingZero, in bestVictoryKey, in hotPolicy, allowScoreTie: false))
                    {
                        stopTargetReached = true;
                        break;
                    }

                    if (hadExternalIncumbent && incumbent.HasCertifiedOverallBound)
                    {
                        if (!allowPaidOptionalPotions
                            && canTrackZeroPaidPrefix
                            && HotEconomicUpperBounds.CannotBeatBound(in boundLedger.ZeroPaidUpperBound, in incumbent, in hotPolicy, allowScoreTie: false))
                        {
                            stoppedByExternalBound = true;
                            break;
                        }

                        if (allowPaidOptionalPotions
                            && HotEconomicUpperBounds.CannotBeatBound(in effectiveRemainingZero, in incumbent, in hotPolicy, allowScoreTie: false)
                            && HotEconomicUpperBounds.CannotBeatBound(in effectiveRemainingPaid, in incumbent, in hotPolicy, allowScoreTie: false))
                        {
                            stoppedByExternalBound = true;
                            break;
                        }
                    }
                }

                if (nextTurnCandidates.Count == 0)
                {
                    if (lastTurnHitPerTurnNodeCap && !hasVictory && boundaryReason == SearchBoundaryReason.None)
                        boundaryReason = SearchBoundaryReason.NodeLimit;
                    break;
                }

                if (lockedEndTurn == 0 && !disablePostVictoryTurnCap && HasExceededPostVictoryTurnCap(
                    hasVictory,
                    in bestVictoryKey,
                    passStartTurn + turnLayer + 1,
                    in hotPolicy,
                    allowPaidOptionalPotions))
                {
                    horizonStopReason = SearchStopReason.PostVictoryTurnLimit;
                    break;
                }

                effectiveTurnBoundaryWidth = (turnLayer <= 2
                    && KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy))
                    ? earlyTurnBoundaryWidth
                    : beamWidth;

                // Stage 8C (Lever P1) Turn-Boundary 2-Pilot Fast Rollouts + Exact Victory Promotion:
                // - When Count <= effectiveTurnBoundaryWidth:
                //   * On non-potion passes (!preferPotionBuckets): run capped top-32 rollouts ONLY when
                //     !hasVictory (or strategy targets remain unsatisfied), and leave ranTurnBoundaryRollout=false
                //     so undamaged/damaged 0-potion lines never suffer premature rollout promotion, turn-cap
                //     shrinkage, or rollout-skewed frontier reordering beyond Wave 2 behavior.
                //   * On paid-potion passes (preferPotionBuckets): run up to max(64, width) whenever victory
                //     still has HP/potion/target upside, enabling rollout-guided retention when 100% of inputs
                //     were rolled out.
                // - When Count > effectiveTurnBoundaryWidth: shortlist M = min(Count, width * 2), roll out all M, promote wins,
                //   then PruneLayer(..., useRolloutScores: true).
                ReadOnlySpan<int> turnBoundaryInput = CollectionsMarshal.AsSpan(nextTurnCandidates);
                bool ranTurnBoundaryRollout = false;
                bool needsTurnBoundaryPrune = turnBoundaryInput.Length > effectiveTurnBoundaryWidth;
                bool protectBossOffense = hotPolicy.IsBossEncounter && (waterfallGiant
                    ? !hasVictory
                    : turnLayer + turnOffset >= BossLateSearchStartLayer);
                bool victoryHasUpside = KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy);
                bool runNonPruneRollout = !hasVictory
                    || !IsCleanTheftRecovery(in bestVictoryKey, in hotPolicy)
                    || (hotPolicy.HasAnyStrategyTargets && !bestVictoryKey.AllStrategyTargetsSatisfied)
                    || (turnPreferPotionBuckets && victoryHasUpside);

                int remainingRolloutTurns = lockedEndTurn > 0 ? maxTurnsForPass - turnLayer - 1 : rolloutHorizonTurns;
                if (turnBoundaryRolloutsActive && rolloutEvaluator != null
                    && remainingRolloutTurns > 0 && (needsTurnBoundaryPrune || runNonPruneRollout))
                {
                    int nonPruneRolloutCap = turnPreferPotionBuckets
                        ? Math.Max(64, effectiveTurnBoundaryWidth)
                        : 32;
                    int shortlistCap = needsTurnBoundaryPrune
                        ? Math.Min(turnBoundaryInput.Length, effectiveTurnBoundaryWidth * 2)
                        : Math.Min(turnBoundaryInput.Length, nonPruneRolloutCap);
                    int shortlistCount;
                    if (turnBoundaryInput.Length > shortlistCap)
                    {
                        long tPt1 = Stopwatch.GetTimestamp();
                        shortlistCount = retention.PruneLayer(
                            turnBoundaryInput,
                            nodeArena,
                            shortlistCap,
                            shortlistBuf.AsSpan(0, shortlistCap),
                            in hotPolicy,
                            isTurnBoundary: true,
                            preferPotionBuckets: turnPreferPotionBuckets,
                            useRolloutScores: false,
                            turnLayer: turnLayer,
                            allowDeathSaveRescue: allowDeathSaveRescue,
                            protectBossOffense: protectBossOffense,
                            isPreRolloutShortlist: true);
                        stats.PruneTurnWallTicks += Stopwatch.GetTimestamp() - tPt1;
                    }
                    else
                    {
                        turnBoundaryInput.CopyTo(shortlistBuf);
                        shortlistCount = turnBoundaryInput.Length;
                    }

                    victories.Clear();
                    bool allRolloutsCompleted = EvaluateRolloutBatches(
                        rolloutEvaluator, shortlistBuf.AsSpan(0, shortlistCount),
                        nodeArena,
                        mainStateArena,
                        rootBundle.Rules,
                        in hotPolicy,
                        in evalLookup,
                        evalMode,
                        Math.Min(rolloutHorizonTurns, remainingRolloutTurns),
                        victories,
                        hasVictory,
                        in bestVictoryKey,
                        ref rolloutStats,
                        budget,
                        relaxRunEndingOngoingHp);

                    if (victories.Count > 0)
                    {
                        ProcessVictories(
                            victories,
                            nodeArena,
                            in hotPolicy,
                            rootPotionCosts,
                            in rootState,
                            rootBundle.Rules,
                            ref bestVictoryId,
                            ref bestVictoryKey,
                            ref hasVictory,
                            ref incumbent,
                            ref incumbentUpdates,
                            ref stopTargetReached, allowPaidOptionalPotions,
                            canCertifyTurn1BfsScore: false, passCoversZeroPaid, passCoversPaid, disableUpperBoundEarlyStop,
                            ref boundLedger, ref firstRoute, in stats);
                        NotifyPassVictoryObserved(in hotPolicy);
                        if (livePreview != null && !checkpointSeed.HasValue && hasVictory && !budget.IsTakeoverRequested
                            && livePreview.TryPromoteFromArena(
                                nodeArena, bestVictoryId, won: true, completedOngoing: false, completedTurn: -1,
                                onlyDeathRoutes: false, boundaryReason: SearchBoundaryReason.None, in stats, tt,
                                reviewedOffset + stats.ExpandedParents,
                                totalTransitionsOffset + stats.Transitions,
                                totalChoicesOffset + stats.ChoiceBranches,
                                totalAllocatedOffset + stats.WorkerAllocatedBytes,
                                forceImmediate: false))
                        {
                            lastProgressReportMs = budget.ElapsedMilliseconds;
                            livePreview.PublishProgress(
                                currentTurn: passStartTurn + turnLayer,
                                completedTurnLayers: turnLayer + 1 + turnOffset,
                                playDepth: 0,
                                expandedNodes: stats.ExpandedParents,
                                reviewedWorldlines: reviewedOffset + stats.ExpandedParents,
                                maxNodes: maxNodesForPass,
                                frontierNodes: nextTurnCandidates.Count,
                                endedNodes: nextTurnCandidates.Count,
                                phaseLabel: phaseLabel,
                                phaseKind: phaseKind,
                                phaseFocusTurn: phaseFocusTurn,
                                requestBudgetMs: (int)Math.Min(int.MaxValue, budget.SoftTimeBudgetMilliseconds),
                                fallbackInterim: null,
                                force: true,
                                passIndex: passIndex,
                                transpositionPrunes: totalTtPrunesOffset + stats.TranspositionPrunes,
                                activeTranspositionEntries: tt.ActiveEntryCount);
                        }
                    }

                    stats.NodeArenaLimitReached |= rolloutStats.NodeArenaLimitReached;
                    if (!allRolloutsCompleted && !stats.NodeArenaLimitReached && !budget.IsTakeoverRequested)
                        boundaryReason = SearchBoundaryReason.TimeLimit;
                    if (boundaryReason == SearchBoundaryReason.None
                        && !stopTargetReached
                        && !stats.HardCapacityLimitReached
                        && !budget.IsTakeoverRequested)
                    {
                        if (budget.IsExtendedAndWon)
                            boundaryReason = SearchBoundaryReason.TimeLimit;
                        else
                            _ = CheckDeterministicWaveBoundary(turnLayer, waveActionDepth: -2, hasRemainingWork: nextTurnCandidates.Count > 0, allowExtension: false);
                    }
                    if (stopTargetReached || !allRolloutsCompleted || budget.IsTakeoverRequested
                        || boundaryReason is SearchBoundaryReason.TimeLimit or SearchBoundaryReason.NodeLimit)
                        break;

                    if (lockedEndTurn == 0 && !disablePostVictoryTurnCap && HasExceededPostVictoryTurnCap(
                        hasVictory,
                        in bestVictoryKey,
                        passStartTurn + turnLayer + 1,
                        in hotPolicy,
                        allowPaidOptionalPotions))
                    {
                        horizonStopReason = SearchStopReason.PostVictoryTurnLimit;
                        break;
                    }

                    if (needsTurnBoundaryPrune)
                    {
                        turnBoundaryInput = shortlistBuf.AsSpan(0, shortlistCount);
                        ranTurnBoundaryRollout = true;
                    }
                    else if (turnPreferPotionBuckets && shortlistCount == turnBoundaryInput.Length)
                    {
                        ranTurnBoundaryRollout = true;
                    }
                }

                effectiveTurnBoundaryWidth = (turnLayer <= 2
                    && KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy))
                    ? earlyTurnBoundaryWidth
                    : beamWidth;

                long tPt2 = Stopwatch.GetTimestamp();
                int nextKept = retention.PruneLayer(
                    turnBoundaryInput,
                    nodeArena,
                    effectiveTurnBoundaryWidth,
                    pruneOutBuf.AsSpan(0, effectiveTurnBoundaryWidth),
                    in hotPolicy,
                    isTurnBoundary: true,
                    preferPotionBuckets: turnPreferPotionBuckets,
                    useRolloutScores: ranTurnBoundaryRollout,
                    turnLayer: turnLayer,
                    allowDeathSaveRescue: allowDeathSaveRescue,
                    protectBossOffense: protectBossOffense);
                stats.PruneTurnWallTicks += Stopwatch.GetTimestamp() - tPt2;
                if (nextKept < nextTurnCandidates.Count || nextTurnCandidates.Count > effectiveTurnBoundaryWidth)
                {
                    anyLossyTruncation = true;
                    if (nextKept < nextTurnCandidates.Count)
                    {
                        RecordDroppedNodesFromPrune(
                            CollectionsMarshal.AsSpan(nextTurnCandidates),
                            pruneOutBuf.AsSpan(0, nextKept),
                            nodeArena,
                            in hotPolicy,
                            canTrackZeroPaidPrefix,
                            canTrackPaidPrefix,
                            ref keptNodeSet,
                            ref boundLedger,
                            maxPotionUses,
                            maxOptionalPaidPotions);
                    }
                }
                stats.HitBeamLimit |= nextKept == effectiveTurnBoundaryWidth && nextTurnCandidates.Count > nextKept;

                currentTurnFrontier.Clear();
                bool layerProgressed = false;
                for (int i = 0; i < nextKept; i++)
                {
                    int nid = pruneOutBuf[i];
                    currentTurnFrontier.Add(nid);
                    ref readonly HotSearchNode n = ref nodeArena.GetRef(nid);
                    int remEnemies = n.AliveEnemyCount + n.RevivingEnemyCount;
                    if (n.EnemyHp < bestSeenEnemyHp)
                    {
                        bestSeenEnemyHp = n.EnemyHp;
                        layerProgressed = true;
                    }
                    if (remEnemies < bestSeenAliveEnemies) { bestSeenAliveEnemies = remEnemies; layerProgressed = true; }
                    if (n.MaxDarkEvoke > bestSeenMaxDarkEvoke) { bestSeenMaxDarkEvoke = n.MaxDarkEvoke; layerProgressed = true; }
                    if (n.TotalPoisonAndDoom > bestSeenPoisonAndDoom) { bestSeenPoisonAndDoom = n.TotalPoisonAndDoom; layerProgressed = true; }
                    if (n.BoardInvestment > bestSeenBoardInvestment) { bestSeenBoardInvestment = n.BoardInvestment; layerProgressed = true; }
                    if (hotPolicy.HasAnyStrategyTargets)
                    {
                        int goalCredit = n.StrategyGoalHpCredit;
                        if (goalCredit > bestSeenStrategyGoalHpCredit)
                        {
                            bestSeenStrategyGoalHpCredit = goalCredit;
                            layerProgressed = true;
                        }
                        int goalCount = n.StrategyGoalCount;
                        if (goalCount > bestSeenStrategyGoalCount)
                        {
                            bestSeenStrategyGoalCount = goalCount;
                            layerProgressed = true;
                        }
                        if (hotPolicy.HasRelicTargets && (n.RelicSatisfiedMask & ~seenRelicSatisfiedMask) != 0)
                        {
                            seenRelicSatisfiedMask |= n.RelicSatisfiedMask;
                            layerProgressed = true;
                        }
                        if (hotPolicy.HasCardPlayTargets)
                        {
                            if (n.CardPlayTargetProgress > bestSeenCardPlayTargetProgress)
                            {
                                bestSeenCardPlayTargetProgress = n.CardPlayTargetProgress;
                                layerProgressed = true;
                            }
                            if (n.CardPlayTargetSum > bestSeenCardPlayTargetSum)
                            {
                                bestSeenCardPlayTargetSum = n.CardPlayTargetSum;
                                layerProgressed = true;
                            }
                        }
                    }
                }

                if (!layerProgressed && hotPolicy.IsBossEncounter)
                    layerProgressed = HasBossBranchProgress(pruneOutBuf.AsSpan(0, nextKept), nodeArena, mainStateArena);
                turnsWithoutProgress = layerProgressed ? 0 : turnsWithoutProgress + 1;
                bool bossExtendedTurnStalled = lockedEndTurn == 0 && hotPolicy.IsBossEncounter
                    && turnLayer + 1 + turnOffset >= DefaultMaxSearchTurns
                    && turnsWithoutProgress >= BossExtensionStallWindow;
                if (nextKept > 0)
                {
                    if (waterfallGiant && !hasVictory && turnLayer == maxTurnsForPass - 1
                        && maxTurnsForPass < initialMaxTurnsForPass + 2)
                    {
                        for (int i = 0; i < nextKept; i++)
                        {
                            ref readonly HotSearchNode keptNode = ref nodeArena.GetRef(pruneOutBuf[i]);
                            if (keptNode.EnemyHp == 0 && keptNode.RevivingEnemyCount == 0 && keptNode.AliveEnemyCount > 0)
                            {
                                maxTurnsForPass++;
                                break;
                            }
                        }
                    }

                    horizonStopReason = turnLayer == maxTurnsForPass - 1 ? SearchStopReason.TurnLimit
                        : bossExtendedTurnStalled ? SearchStopReason.BossStagnation
                        : lockedEndTurn == 0 && turnsWithoutProgress >= HotSearchConstants.SetupValueHorizonTurns ? SearchStopReason.ProgressStall
                        : SearchStopReason.None;
                    if (horizonStopReason != SearchStopReason.None)
                    {
                        if (!hasVictory)
                            boundaryReason = SearchBoundaryReason.TurnLimit;
                        break;
                    }
                }

                if (currentTurnFrontier.Count > 0)
                {
                    long tCmpEnd = Stopwatch.GetTimestamp();
                    CompactPackedStates(nodeArena, ref mainStateArena, ref compactStateArena, tt, expander,
                        ref stats, ref peakTranspositionCount, ref peakStandPatCacheCount, CollectionsMarshal.AsSpan(currentTurnFrontier));
                    stats.CompactWallTicks += Stopwatch.GetTimestamp() - tCmpEnd;
                }
            }
        }
        finally
        {
            retention.ClearTurnSetupGroups();
            retention.AllowDeathSaveRescue = prevAllowDeathSaveRescue;
            if (pruneOutBuf != null)
                ArrayPool<int>.Shared.Return(pruneOutBuf, clearArray: false);
            if (shortlistBuf != null)
                ArrayPool<int>.Shared.Return(shortlistBuf, clearArray: false);
            if (nextTurnPruneBuf != null)
                ArrayPool<int>.Shared.Return(nextTurnPruneBuf, clearArray: false);
            if (parentTailBuf != null)
                ArrayPool<int>.Shared.Return(parentTailBuf, clearArray: false);
            keptNodeSet.Dispose();
        }

        stats.HitTurnNodeLimit = anyTurnHitPerTurnNodeCap;
        stats.HitParentLimit = stats.ExpandedParents >= maxNodesForPass;
        bool capacityBounded = stats.HardCapacityLimitReached || stats.CapacityExceededDrops > 0;
        if (capacityBounded
            || stats.DuplicateCardsPruned > 0
            || stats.NoOpPotionsPruned > 0
            || stats.FingerprintOnlyTranspositionPrunes > 0
            || stats.UnverifiedChoicePrunes > 0)
        {
            boundLedger.DroppedZeroPaidBound = HotTrackUpperBound.Unbounded;
            boundLedger.DroppedPaidBound = HotTrackUpperBound.Unbounded;
            boundLedger.DroppedAnyUnprovenWin = true;
        }
        // Exact PackedEquals+Dominates TT pruning (FingerprintOnlyTranspositionPrunes == 0) and sound
        // incumbent pruning (when backed by a clean victory or external incumbent) preserve global optimality.
        bool wasLosslesslyExhausted = CanCertifyLosslessExhaustion(
            isRestrictedPass,
            isNoOpPotionCertBlocked,
            stoppedByExternalBound,
            anyLossyTruncation,
            anyTurnHitPerTurnNodeCap,
            horizonStopReason,
            stopTargetReached,
            capacityBounded,
            boundaryReason,
            hasVictory,
            hasBestFallback,
            hadExternalIncumbent,
            in stats);
        // Zero-truncation no-victory exhaustion: allows exact PackedEquals+Dominates TT deduplication
        // (never drops a reachable win when zero beam/node/choice/action truncations, zero incumbent prunes,
        // and zero fingerprint-only post-compaction TT prunes occurred).
        bool isNoVictoryExhausted = !stoppedByExternalBound && CanCertifyNoVictoryExhaustion(
            isRestrictedPass,
            hasVictory,
            anyLossyTruncation,
            anyTurnHitPerTurnNodeCap,
            enableStructuralDedup,
            enableEnhancedRetention,
            horizonStopReason,
            stopTargetReached,
            capacityBounded,
            boundaryReason,
            hasBestFallback,
            in stats,
            boundLedger.DroppedAnyUnprovenWin);
        SearchStopReason stopReason = stats.HardCapacityLimitReached ? SearchStopReason.CapacityLimit
            : boundLedger.CertifiedByUpperBound ? SearchStopReason.CertifiedCompletion
            : stopTargetReached ? SearchStopReason.PlayerTarget
            : wasLosslesslyExhausted ? SearchStopReason.CertifiedCompletion
            : horizonStopReason != SearchStopReason.None ? horizonStopReason
            : boundaryReason == SearchBoundaryReason.TimeLimit ? SearchStopReason.TimeLimit
            : (stats.ExpandedParents >= maxNodesForPass || boundaryReason == SearchBoundaryReason.NodeLimit) ? SearchStopReason.NodeLimit
            : lastTurnHitPerTurnNodeCap ? SearchStopReason.PerTurnNodeLimit
            : capacityBounded ? SearchStopReason.CapacityLimit
            : stats.ActionLimitTruncations > 0 ? SearchStopReason.ActionLimit
            : anyTurnHitPerTurnNodeCap ? SearchStopReason.PerTurnNodeLimit
            : SearchStopReason.PrunedFrontierExhausted;
        if (capacityBounded && !hasVictory && boundaryReason == SearchBoundaryReason.None)
            boundaryReason = SearchBoundaryReason.DynamicResolution;

        bool frontierExhaustedInDefeat = !hasVictory
            && !stoppedByExternalBound
            && stats.IncumbentPrunes == 0
            && !capacityBounded
            && boundaryReason == SearchBoundaryReason.None
            && !lastTurnHitPerTurnNodeCap
            && horizonStopReason == SearchStopReason.None
            && hasBestFallback
            && !bestFallbackKey.Survives;

        bool frontierExhaustedInEventDefeat = !hasVictory
            && !stoppedByExternalBound
            && stats.IncumbentPrunes == 0
            && !capacityBounded
            && boundaryReason == SearchBoundaryReason.None
            && !lastTurnHitPerTurnNodeCap
            && horizonStopReason == SearchStopReason.None
            && hasBestFallback
            && bestFallbackKey.IsEventDefeat;

        int chosenId;
        HotRouteKey chosenKey;
        bool chosenHasCompletedTurnOngoing;
        int chosenCompletedOngoingTurn;
        bool onlyDeathRoutes;
        bool isMidTurnFallback;

        if (hasVictory)
        {
            chosenId = bestVictoryId;
            chosenKey = bestVictoryKey;
            chosenHasCompletedTurnOngoing = hasCompletedTurnOngoing;
            chosenCompletedOngoingTurn = hasCompletedTurnOngoing ? bestCompletedTurnOngoingTurn : -1;
            onlyDeathRoutes = false;
            isMidTurnFallback = false;
        }
        else if (hotPolicy.HasCardPlayTargets)
        {
            // 找不到满足「至少打出 x 次」的生还胜利路线时，在所有候选路线中取打出次数之和最多者兜底。
            chosenId = -1;
            chosenKey = default;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = false;
            isMidTurnFallback = false;
            if (hasCompletedTurnOngoing)
            {
                chosenId = bestCompletedTurnOngoingId;
                chosenKey = bestCompletedTurnOngoingKey;
                chosenHasCompletedTurnOngoing = true;
                chosenCompletedOngoingTurn = bestCompletedTurnOngoingTurn;
            }
            if (hasBestFallback
                && (chosenId < 0
                    || HotRouteQuality.IsBetter(in bestFallbackKey, in chosenKey, in hotPolicy, includeOptionalPotionCost: true)))
            {
                chosenId = bestFallbackId;
                chosenKey = bestFallbackKey;
                chosenHasCompletedTurnOngoing = false;
                chosenCompletedOngoingTurn = -1;
            }
            if (hasMidTurnOngoing
                && (chosenId < 0
                    || HotRouteQuality.IsBetter(in bestMidTurnOngoingKey, in chosenKey, in hotPolicy, includeOptionalPotionCost: true)))
            {
                chosenId = bestMidTurnOngoingId;
                chosenKey = bestMidTurnOngoingKey;
                chosenHasCompletedTurnOngoing = false;
                chosenCompletedOngoingTurn = -1;
                isMidTurnFallback = true;
            }
            if (chosenId < 0)
            {
                chosenId = bestFallbackId;
                chosenKey = bestFallbackKey;
                isMidTurnFallback = true;
            }
            if (!chosenKey.Survives)
                onlyDeathRoutes = true;
        }
        else if (frontierExhaustedInDefeat)
        {
            // Retain the terminal defeat route for the UI. The stop reason carries the separate exhaustion proof.
            chosenId = bestFallbackId;
            chosenKey = bestFallbackKey;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = true;
            isMidTurnFallback = false;
        }
        else if (frontierExhaustedInEventDefeat)
        {
            // Every explored branch ended in EventDefeat (e.g. BattlewornDummy timed out & escaped on Turn 3).
            // Return the full EventDefeat route (not an earlier truncated turn) with BoundaryReason = EventDefeat.
            boundaryReason = SearchBoundaryReason.EventDefeat;
            chosenId = bestFallbackId;
            chosenKey = bestFallbackKey;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = false;
            isMidTurnFallback = false;
        }
        else if (hasCompletedTurnOngoing)
        {
            chosenId = bestCompletedTurnOngoingId;
            chosenKey = bestCompletedTurnOngoingKey;
            chosenHasCompletedTurnOngoing = true;
            chosenCompletedOngoingTurn = bestCompletedTurnOngoingTurn;
            onlyDeathRoutes = false;
            isMidTurnFallback = false;
        }
        else if (hasBestFallback)
        {
            // No surviving EndTurn route exists on this turn (e.g. every legal EndTurn is lethal or times out an event).
            // Return the best terminal/EndTurn fallback with accurate OnlyDeathRoutes / EventDefeat rather than a
            // truncated mid-turn node that omits EndTurn and triggers repeated PlanExhaustedWithoutEndTurn loops.
            chosenId = bestFallbackId;
            chosenKey = bestFallbackKey;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = !bestFallbackKey.Survives;
            isMidTurnFallback = false;
            if (bestFallbackKey.IsEventDefeat && boundaryReason == SearchBoundaryReason.None)
                boundaryReason = SearchBoundaryReason.EventDefeat;
        }
        else if (hasMidTurnOngoing)
        {
            // Last-resort fallback only when zero EndTurn/terminal nodes were materialized (e.g. capacity drop).
            chosenId = bestMidTurnOngoingId;
            chosenKey = bestMidTurnOngoingKey;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = false;
            isMidTurnFallback = true;
        }
        else
        {
            chosenId = bestFallbackId;
            chosenKey = bestFallbackKey;
            chosenHasCompletedTurnOngoing = false;
            chosenCompletedOngoingTurn = -1;
            onlyDeathRoutes = false;
            isMidTurnFallback = true;
        }

        if (tt.ActiveEntryCount > peakTranspositionCount)
            peakTranspositionCount = tt.ActiveEntryCount;
        if (expander.StandPatCacheCount > peakStandPatCacheCount)
            peakStandPatCacheCount = expander.StandPatCacheCount;

        stats.WorkerAllocatedBytes += rolloutStats.RolloutAllocatedBytes;

        passClock.Stop();
        return new HotPassOutcome(
            BestNodeId: chosenId,
            BestKey: chosenKey,
            HasBest: chosenId >= 0,
            HasVictory: hasVictory,
            HasCompletedTurnOngoing: chosenHasCompletedTurnOngoing,
            CompletedOngoingTurn: chosenCompletedOngoingTurn,
            IsMidTurnFallback: isMidTurnFallback,
            OnlyDeathRoutes: onlyDeathRoutes,
            StopReason: stopReason,
            CapacityBounded: capacityBounded,
            BoundaryReason: boundaryReason,
            SearchedTurns: Math.Max(1, searchedTurns),
            PrimaryIncumbentUpdates: incumbentUpdates,
            PeakTranspositionCount: peakTranspositionCount,
            PeakStandPatCacheCount: peakStandPatCacheCount,
            Stats: stats,
            RolloutStats: rolloutStats,
            Elapsed: passClock.Elapsed,
            Gen0: Math.Max(0, GC.CollectionCount(0) - gen0Start),
            Gen1: Math.Max(0, GC.CollectionCount(1) - gen1Start),
            Gen2: Math.Max(0, GC.CollectionCount(2) - gen2Start),
            GcPause: GC.GetTotalPauseDuration() - gcPauseStart,
            WasLosslesslyExhausted: wasLosslesslyExhausted,
            IsNoVictoryExhausted: isNoVictoryExhausted,
            BestExtraTurnT1NodeId: bestExtraTurnT1NodeId,
            ProvableZeroPaidUpperBound: canTrackZeroPaidPrefix ? boundLedger.ZeroPaidUpperBound : HotTrackUpperBound.Unbounded,
            ProvablePaidUpperBound: canTrackPaidPrefix ? boundLedger.PaidUpperBound : HotTrackUpperBound.Unbounded,
            DroppedZeroPaidUpperBound: canTrackZeroPaidPrefix ? boundLedger.DroppedZeroPaidBound : HotTrackUpperBound.Unbounded,
            DroppedPaidUpperBound: canTrackPaidPrefix ? boundLedger.DroppedPaidBound : HotTrackUpperBound.Unbounded,
            DroppedAnyUnprovenWin: boundLedger.DroppedAnyUnprovenWin,
            HardPotionConstraintBypassedByPrePlayVictory: prePlayVictoryBypassedHardPotionConstraint,
            PeakNodeArenaCount: nodeArena.Count,
            PeakChoiceArenaCount: nodeArena.ChoiceSelectionCount);
    }

    private static bool EvaluateRolloutBatches(
        HotRolloutEvaluator evaluator,
        ReadOnlySpan<int> roots,
        HotNodeArena arena,
        PackedStateArena states,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup lookup,
        HotEvalMode mode,
        int horizon,
        List<int> victories,
        bool hasExistingBestVictory,
        in HotRouteKey existingBestVictoryKey,
        ref HotRolloutStats stats,
        HotSearchBudget budget,
        bool relaxRunEndingOngoingHp = false)
    {
        bool runningHasBest = hasExistingBestVictory;
        HotRouteKey runningBestKey = existingBestVictoryKey;
        for (int offset = 0; offset < roots.Length; offset += RolloutBatchSize)
        {
            if (budget.IsTakeoverRequested || budget.IsTimeExpired)
                return false;
            evaluator.EvaluateTurnBoundary(roots.Slice(offset, Math.Min(RolloutBatchSize, roots.Length - offset)),
                arena, states, rules, in policy, in lookup, mode, horizon, victories,
                ref runningHasBest, ref runningBestKey, ref stats, budget.CancellationToken,
                relaxRunEndingOngoingHp);
            if (stats.NodeArenaLimitReached)
                return false;
        }
        return true;
    }

    private static bool HasBossBranchProgress(ReadOnlySpan<int> frontier, HotNodeArena arena, PackedStateArena states)
    {
        const int phaseProbeCount = 8;
        const HotEnemyFlags phaseFlags = HotEnemyFlags.Awake | HotEnemyFlags.Hatched | HotEnemyFlags.BeetleCharged
            | HotEnemyFlags.AmalgamDied | HotEnemyFlags.HasSummoned;
        CombatHotState before = default;
        CombatHotState after = default;
        int phaseProbeStride = Math.Max(1, frontier.Length / phaseProbeCount);
        for (int i = 0; i < frontier.Length; i++)
        {
            ref readonly HotSearchNode node = ref arena.GetRef(frontier[i]);
            int startId = node.ParentId;
            while (arena.GetRef(startId).ActionsThisTurn != 0)
                startId = arena.GetRef(startId).ParentId;
            ref readonly HotSearchNode start = ref arena.GetRef(startId);
            if (node.EnemyHp < start.EnemyHp
                || node.AliveEnemyCount + node.RevivingEnemyCount < start.AliveEnemyCount + start.RevivingEnemyCount
                || node.TotalPoisonAndDoom > start.TotalPoisonAndDoom
                || node.MaxDarkEvoke > start.MaxDarkEvoke
                || node.StrategyGoalCount > start.StrategyGoalCount
                || node.StrategyGoalHpCredit > start.StrategyGoalHpCredit
                || node.RelicDistance < start.RelicDistance
                || (node.BoardInvestment > start.BoardInvestment && node.SetupScore > start.SetupScore))
            {
                return true;
            }

            if (i % phaseProbeStride != 0 || i / phaseProbeStride >= phaseProbeCount)
                continue;

            HotStatePacker.Unpack(states.GetSpan(start.StateHandle), ref before);
            HotStatePacker.Unpack(states.GetSpan(node.StateHandle), ref after);
            if (before.EnemyCount != after.EnemyCount)
                return true;
            for (int slot = 0; slot < before.EnemyCount; slot++)
            {
                ref readonly HotEnemy previous = ref before.Enemies[slot];
                ref readonly HotEnemy current = ref after.Enemies[slot];
                if (current.Vital.CombatId != previous.Vital.CombatId || current.MonsterDefId != previous.MonsterDefId
                    || current.Vital.MaxHp != previous.Vital.MaxHp
                    || current.DeathPhase != previous.DeathPhase || current.SteamPhase != previous.SteamPhase
                    || ((current.Flags ^ previous.Flags) & phaseFlags) != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Selects up to <paramref name="maxTotal"/> Stand-Pat candidates balanced across active potion buckets
    /// (<c>0, 1, 2, 3+</c>) so 0-potion nodes do not starve potion buckets of Stand-Pat lookahead.
    /// Zero heap allocation, 100% deterministic.
    /// </summary>
    private static int SelectStandPatCandidatesPerBucket(
        ReadOnlySpan<int> activeFrontier,
        HotNodeArena arena,
        in HotSearchPolicy policy,
        bool preferPotionBuckets,
        Span<int> output,
        bool baseScoreOnly)
    {
        int n = activeFrontier.Length;
        int cap = Math.Min(n, output.Length);
        if (cap <= 0)
            return 0;
        if (baseScoreOnly)
        {
            activeFrontier[..cap].CopyTo(output);
            return cap;
        }

        bool preserveEnergy = policy.HasEnergyCarryoverRelic && cap >= 4 && cap < n;

        Span<int> counts = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        counts.Clear();
        Span<int> energyCounts = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        energyCounts.Clear();
        for (int i = 0; i < n; i++)
        {
            ref readonly HotSearchNode node = ref arena.GetRef(activeFrontier[i]);
            int b = HotBeamRetention.ComputePotionBucketIndex(in node);
            counts[b]++;
            if (preserveEnergy && node.Energy > 0)
                energyCounts[b]++;
        }

        int activeBuckets = 0;
        int onlyBucket = 0;
        for (int b = 0; b < HotBeamRetention.MaxPotionBuckets; b++)
        {
            if (counts[b] > 0)
            {
                activeBuckets++;
                onlyBucket = b;
            }
        }
        if (activeBuckets <= 1 && !preserveEnergy)
        {
            activeFrontier[..cap].CopyTo(output);
            return cap;
        }

        // Compute per-bucket quotas (round-robin starting from bucket 1 when preferring potions).
        Span<int> quotas = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        quotas.Clear();
        if (activeBuckets <= 1)
        {
            quotas[onlyBucket] = cap;
        }
        else
        {
            int remaining = cap;
            int startBucket = preferPotionBuckets ? 1 : 0;
            while (remaining > 0)
            {
                bool progressed = false;
                for (int step = 0; step < HotBeamRetention.MaxPotionBuckets && remaining > 0; step++)
                {
                    int b = (startBucket + step) % HotBeamRetention.MaxPotionBuckets;
                    if (quotas[b] < counts[b])
                    {
                        quotas[b]++;
                        remaining--;
                        progressed = true;
                    }
                }
                if (!progressed)
                    break;
            }
        }

        Span<int> energyReserve = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        energyReserve.Clear();
        if (preserveEnergy)
        {
            for (int b = 0; b < HotBeamRetention.MaxPotionBuckets; b++)
            {
                if (quotas[b] >= 4 && energyCounts[b] > 0)
                    energyReserve[b] = Math.Min(Math.Min(2, quotas[b] / 4), energyCounts[b]);
            }
        }

        // Single pass over Score-sorted activeFrontier collecting the top quotas[b] from each bucket,
        // reserving up to min(2, quota/4) seats per active bucket for Energy > 0 lines under carryover energy relics.
        Span<int> taken = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        taken.Clear();
        Span<int> takenEnergy = stackalloc int[HotBeamRetention.MaxPotionBuckets];
        takenEnergy.Clear();
        int written = 0;
        for (int i = 0; i < n && written < cap; i++)
        {
            int nid = activeFrontier[i];
            ref readonly HotSearchNode node = ref arena.GetRef(nid);
            int b = HotBeamRetention.ComputePotionBucketIndex(in node);
            if (taken[b] >= quotas[b])
                continue;
            if (preserveEnergy)
            {
                if (node.Energy == 0)
                {
                    int stillNeedEnergy = energyReserve[b] - takenEnergy[b];
                    if (stillNeedEnergy > 0 && (quotas[b] - taken[b]) <= stillNeedEnergy)
                        continue;
                }
                else
                {
                    takenEnergy[b]++;
                }
            }
            taken[b]++;
            output[written++] = nid;
        }
        return written;
    }

    private struct HotPassBoundLedger
    {
        public HotTrackUpperBound ZeroPaidUpperBound;
        public HotTrackUpperBound PaidUpperBound;
        public HotTrackUpperBound BestZeroPaidWinBound;
        public HotTrackUpperBound BestPaidWinBound;
        public HotTrackUpperBound DroppedZeroPaidBound;
        public HotTrackUpperBound DroppedPaidBound;
        public bool DroppedAnyUnprovenWin;
        public bool CertifiedByUpperBound;

        public readonly HotTrackUpperBound DroppedOverallBound
            => HotTrackUpperBound.UnionOf(in DroppedZeroPaidBound, in DroppedPaidBound);
    }

    /// <summary>
    /// Zero-allocation pooled generation-stamped open-addressed set used to identify
    /// dropped frontier nodes (<c>allCandidates \ kept</c>) in O(|allCandidates| + |kept|) time.
    /// </summary>
    private struct KeptNodeStampSet : IDisposable
    {
        private int[]? _keys;
        private int[]? _stamps;
        private int _mask;
        private int _stamp;

        public void Populate(ReadOnlySpan<int> kept)
        {
            int required = Math.Max(64, kept.Length * 2);
            int size = 64;
            while (size < required)
                size <<= 1;

            if (_keys == null || _mask + 1 < size)
            {
                if (_keys != null)
                    ArrayPool<int>.Shared.Return(_keys, clearArray: false);
                if (_stamps != null)
                    ArrayPool<int>.Shared.Return(_stamps, clearArray: false);
                _keys = ArrayPool<int>.Shared.Rent(size);
                _stamps = ArrayPool<int>.Shared.Rent(size);
                Array.Clear(_stamps, 0, size);
                _mask = size - 1;
                _stamp = 0;
            }

            int stamp = ++_stamp;
            if (stamp == 0)
            {
                Array.Clear(_stamps!, 0, _mask + 1);
                stamp = _stamp = 1;
            }

            int[] keys = _keys!;
            int[] stamps = _stamps!;
            int mask = _mask;
            for (int i = 0; i < kept.Length; i++)
            {
                int id = kept[i];
                int slot = (int)((uint)id * 2654435761u) & mask;
                while (stamps[slot] == stamp && keys[slot] != id)
                    slot = (slot + 1) & mask;
                stamps[slot] = stamp;
                keys[slot] = id;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool Contains(int id)
        {
            int[] keys = _keys!;
            int[] stamps = _stamps!;
            int mask = _mask;
            int stamp = _stamp;
            int slot = (int)((uint)id * 2654435761u) & mask;
            while (stamps[slot] == stamp)
            {
                if (keys[slot] == id)
                    return true;
                slot = (slot + 1) & mask;
            }
            return false;
        }

        public void Dispose()
        {
            if (_keys != null)
            {
                ArrayPool<int>.Shared.Return(_keys, clearArray: false);
                _keys = null;
            }
            if (_stamps != null)
            {
                ArrayPool<int>.Shared.Return(_stamps, clearArray: false);
                _stamps = null;
            }
            _mask = 0;
            _stamp = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MergeWaveDroppedBounds(
        HotParallelExpander expander,
        bool canTrackZeroPaidPrefix,
        bool canTrackPaidPrefix,
        ref HotPassBoundLedger boundLedger)
    {
        if (expander.LastWaveDroppedAnyUnprovenWin)
            boundLedger.DroppedAnyUnprovenWin = true;
        if (canTrackZeroPaidPrefix)
        {
            HotTrackUpperBound z = expander.LastWaveDroppedZeroPaidBound;
            boundLedger.DroppedZeroPaidBound = HotTrackUpperBound.UnionOf(in boundLedger.DroppedZeroPaidBound, in z);
        }
        if (canTrackPaidPrefix)
        {
            HotTrackUpperBound p = expander.LastWaveDroppedPaidBound;
            boundLedger.DroppedPaidBound = HotTrackUpperBound.UnionOf(in boundLedger.DroppedPaidBound, in p);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordDroppedNode(
        in HotSearchNode node,
        in HotSearchPolicy hotPolicy,
        bool canTrackZeroPaidPrefix,
        bool canTrackPaidPrefix,
        ref HotPassBoundLedger boundLedger,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        if (node.IsDefeat || node.IsEventDefeat)
            return;

        boundLedger.DroppedAnyUnprovenWin = true;
        if (canTrackZeroPaidPrefix && boundLedger.DroppedZeroPaidBound.IsBounded)
        {
            HotTrackUpperBound z = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                in node, in hotPolicy, maxPotionUses, maxOptionalPaidPotions);
            boundLedger.DroppedZeroPaidBound = HotTrackUpperBound.UnionOf(in boundLedger.DroppedZeroPaidBound, in z);
        }
        if (canTrackPaidPrefix && boundLedger.DroppedPaidBound.IsBounded)
        {
            HotTrackUpperBound p = HotEconomicUpperBounds.ComputePaidTrackNodeBound(
                in node, in hotPolicy, maxPotionUses, maxOptionalPaidPotions);
            boundLedger.DroppedPaidBound = HotTrackUpperBound.UnionOf(in boundLedger.DroppedPaidBound, in p);
        }
    }

    private static void RecordDroppedNodeSlice(
        ReadOnlySpan<int> droppedNodes,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        bool canTrackZeroPaidPrefix,
        bool canTrackPaidPrefix,
        ref HotPassBoundLedger boundLedger,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        if (droppedNodes.Length == 0)
            return;
        if (boundLedger.DroppedAnyUnprovenWin
            && (!canTrackZeroPaidPrefix || !boundLedger.DroppedZeroPaidBound.IsBounded)
            && (!canTrackPaidPrefix || !boundLedger.DroppedPaidBound.IsBounded))
        {
            return;
        }

        for (int i = 0; i < droppedNodes.Length; i++)
        {
            RecordDroppedNode(
                in nodeArena.GetRef(droppedNodes[i]),
                in hotPolicy,
                canTrackZeroPaidPrefix,
                canTrackPaidPrefix,
                ref boundLedger,
                maxPotionUses,
                maxOptionalPaidPotions);
        }
    }

    private static void RecordDroppedNodesFromPrune(
        ReadOnlySpan<int> allCandidates,
        ReadOnlySpan<int> kept,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        bool canTrackZeroPaidPrefix,
        bool canTrackPaidPrefix,
        ref KeptNodeStampSet keptSet,
        ref HotPassBoundLedger boundLedger,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        if (kept.Length >= allCandidates.Length)
            return;
        if (boundLedger.DroppedAnyUnprovenWin
            && (!canTrackZeroPaidPrefix || !boundLedger.DroppedZeroPaidBound.IsBounded)
            && (!canTrackPaidPrefix || !boundLedger.DroppedPaidBound.IsBounded))
        {
            return;
        }

        keptSet.Populate(kept);
        for (int i = 0; i < allCandidates.Length; i++)
        {
            int nid = allCandidates[i];
            if (keptSet.Contains(nid))
                continue;
            RecordDroppedNode(
                in nodeArena.GetRef(nid),
                in hotPolicy,
                canTrackZeroPaidPrefix,
                canTrackPaidPrefix,
                ref boundLedger,
                maxPotionUses,
                maxOptionalPaidPotions);
        }
    }

    private static void RecordPruneThreshold(
        in HotIncumbentBound usedBound,
        in HotSearchPolicy policy,
        bool waveAllowPaid,
        ref HotTrackUpperBound prunedZeroBound,
        ref HotTrackUpperBound prunedPaidBound)
    {
        // Every L3-pruned node is strictly dominated by usedBound on Steps 1–9 (never pruned on a Step 9 tie),
        // so MinEnemyHp = int.MaxValue and MaxVictoryScore = long.MinValue certifies it cannot beat any incumbent >=_{1..9} usedBound.
        if (!waveAllowPaid && usedBound.HasCertifiedZeroPotionBound)
        {
            bool zeroPrunedHasGrowth = usedBound.BestZeroPotionStrategyGoalHpCredit > 0
                || usedBound.BestZeroPotionStrategyGoalCount > 0
                || (policy.HasPotentialGrowthUpside && !policy.CanSubtreeBecomeBounded);
            HotTrackUpperBound zPruned = new(
                isBounded: true,
                maxValueCenti: usedBound.BestZeroPotionHpDeltaCenti,
                maxNetHpDeltaCenti: usedBound.BestZeroPotionHpDeltaCenti,
                requiresAllTargets: policy.HasAnyStrategyTargets,
                hasUnboundedGrowthUpside: zeroPrunedHasGrowth,
                minProjectedBattleHpLost: usedBound.BestZeroPotionBattleHpLost,
                minProjectedBattlePotions: policy.BattlePotionsUsedSoFar,
                minCombatEndedTurn: usedBound.BestZeroPotionEndTurn,
                minEnemyHp: int.MaxValue,
                maxVictoryScore: long.MinValue);
            prunedZeroBound = HotTrackUpperBound.UnionOf(in prunedZeroBound, in zPruned);
        }

        if (usedBound.HasCertifiedOverallBound)
        {
            bool overallPrunedHasGrowth = usedBound.BestOverallStrategyGoalHpCredit > 0
                || usedBound.BestOverallStrategyGoalCount > 0
                || (policy.HasPotentialGrowthUpside && !policy.CanSubtreeBecomeBounded);
            HotTrackUpperBound oPruned = new(
                isBounded: true,
                maxValueCenti: usedBound.BestOverallValueCenti,
                maxNetHpDeltaCenti: usedBound.BestOverallHpDeltaCenti,
                requiresAllTargets: policy.HasAnyStrategyTargets,
                hasUnboundedGrowthUpside: overallPrunedHasGrowth,
                minProjectedBattleHpLost: usedBound.BestOverallBattleHpLost,
                minProjectedBattlePotions: usedBound.BestOverallPotionCount,
                minCombatEndedTurn: usedBound.BestOverallEndTurn,
                minEnemyHp: int.MaxValue,
                maxVictoryScore: long.MinValue);
            prunedZeroBound = HotTrackUpperBound.UnionOf(in prunedZeroBound, in oPruned);
            if (waveAllowPaid)
                prunedPaidBound = HotTrackUpperBound.UnionOf(in prunedPaidBound, in oPruned);
        }
    }

    private static bool ProcessVictories(
        List<int> victories,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        in CombatHotState rootState,
        HotRules rules,
        ref int bestVictoryId,
        ref HotRouteKey bestVictoryKey,
        ref bool hasVictory,
        ref HotIncumbentBound incumbent,
        ref int incumbentUpdates,
        ref bool stopTargetReached,
        bool allowPaidOptionalPotions,
        bool canCertifyTurn1BfsScore,
        bool passCoversZeroPaid,
        bool passCoversPaid,
        bool disableUpperBoundEarlyStop,
        ref HotPassBoundLedger boundLedger,
        ref RouteFoundCallback? firstRoute,
        in HotWaveStats stats,
        bool evaluateStopTarget = true)
    {
        bool bestUpdated = false;
        for (int i = 0; i < victories.Count; i++)
        {
            int nid = victories[i];
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nid);
            HotRouteKey key = HotRouteQuality.Capture(in node, in hotPolicy);

            if (!HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy))
                continue;

            if (key.Won
                && key.Survives
                && key.DeathSaveUseCount == 0
                && key.HasCentiPrecision
                && IsCleanTheftRecovery(in key, in hotPolicy))
            {
                long vCenti = (long)key.NetPersistentHpDeltaCenti - key.NetPotionOpportunityCostCenti;
                bool winHasGrowthUpside = key.StrategyGoalHpCredit > 0
                    || key.StrategyGoalCount > 0
                    || (hotPolicy.HasPotentialGrowthUpside && !hotPolicy.CanSubtreeBecomeBounded);
                HotTrackUpperBound winBound = new(
                    isBounded: true,
                    maxValueCenti: vCenti,
                    maxNetHpDeltaCenti: key.NetPersistentHpDeltaCenti,
                    requiresAllTargets: hotPolicy.HasAnyStrategyTargets,
                    hasUnboundedGrowthUpside: winHasGrowthUpside,
                    minProjectedBattleHpLost: key.ProjectedBattleHpLost,
                    minProjectedBattlePotions: key.ProjectedBattlePotionCount,
                    minCombatEndedTurn: key.CombatEndedTurn,
                    minEnemyHp: key.EnemyHp,
                    maxVictoryScore: key.Score);
                if (key.OptionalPaidPotionCount == 0)
                {
                    boundLedger.BestZeroPaidWinBound = HotTrackUpperBound.UnionOf(
                        in boundLedger.BestZeroPaidWinBound, in winBound);
                }
                else
                {
                    boundLedger.BestPaidWinBound = HotTrackUpperBound.UnionOf(
                        in boundLedger.BestPaidWinBound, in winBound);
                }

                if (HotEvaluator.TryUpdateCertifiedIncumbent(ref incumbent, in key, in hotPolicy))
                    incumbentUpdates++;
            }

            if (!hasVictory || HotRouteQuality.IsBetter(in key, in bestVictoryKey, in hotPolicy, includeOptionalPotionCost: true))
            {
                hasVictory = true;
                bestVictoryId = nid;
                bestVictoryKey = key;
                bestUpdated = true;
            }
        }

        if (bestUpdated && evaluateStopTarget)
        {
            FinalizeUpdatedVictory(
                in hotPolicy,
                rootPotionCosts,
                in rootState,
                rules,
                bestVictoryId,
                in bestVictoryKey,
                ref stopTargetReached,
                allowPaidOptionalPotions,
                canCertifyTurn1BfsScore,
                passCoversZeroPaid,
                passCoversPaid,
                disableUpperBoundEarlyStop,
                ref boundLedger,
                ref firstRoute,
                in stats);
        }
        return bestUpdated;
    }

    private static void FinalizeUpdatedVictory(
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        in CombatHotState rootState,
        HotRules rules,
        int bestVictoryId,
        in HotRouteKey bestVictoryKey,
        ref bool stopTargetReached,
        bool allowPaidOptionalPotions,
        bool canCertifyTurn1BfsScore,
        bool passCoversZeroPaid,
        bool passCoversPaid,
        bool disableUpperBoundEarlyStop,
        ref HotPassBoundLedger boundLedger,
        ref RouteFoundCallback? firstRoute,
        in HotWaveStats stats)
    {
        if (!disableUpperBoundEarlyStop)
        {
            bool isTurn1Win = canCertifyTurn1BfsScore && bestVictoryKey.CombatEndedTurn == hotPolicy.StartTurnNumber;
            bool zeroTrackOptimal = HotEconomicUpperBounds.CannotBeat(
                in boundLedger.ZeroPaidUpperBound,
                in bestVictoryKey,
                in hotPolicy,
                allowScoreTie: isTurn1Win && passCoversZeroPaid);
            bool paidTrackOptimal = HotEconomicUpperBounds.CannotBeat(
                in boundLedger.PaidUpperBound,
                in bestVictoryKey,
                in hotPolicy,
                allowScoreTie: isTurn1Win && passCoversPaid);

            if (zeroTrackOptimal && paidTrackOptimal)
            {
                stopTargetReached = true;
                boundLedger.CertifiedByUpperBound = true;
            }
            else if (!allowPaidOptionalPotions && zeroTrackOptimal)
            {
                stopTargetReached = true;
            }
            else
            {
                stopTargetReached = HotRouteQuality.MeetsVictoryStopTarget(in bestVictoryKey, in hotPolicy)
                    && (!allowPaidOptionalPotions
                        || !HotPotionPolicy.CanAnyPaidPotionImproveOn(in bestVictoryKey, in hotPolicy, rootPotionCosts, in rootState, rules));
            }
        }

        if (firstRoute != null)
        {
            firstRoute(bestVictoryId, in bestVictoryKey, in stats);
            firstRoute = null;
        }
    }

    private static bool MeetsPlayerTarget(
        in HotRouteKey key,
        in HotSearchPolicy policy,
        short[] rootPotionCosts,
        in CombatHotState rootState,
        HotRules rules)
        => HotRouteQuality.MeetsVictoryStopTarget(in key, in policy)
            && (policy.EffectivePotionPolicy != SolverPotionPolicy.Smart
                || !HotPotionPolicy.CanAnyPaidPotionImproveOn(in key, in policy, rootPotionCosts, in rootState, rules));

    private static bool TrySelectPrePlayAutoVictory(
        List<int> victories,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        ref int bestVictoryId,
        ref HotRouteKey bestVictoryKey,
        ref bool hasVictory)
    {
        bool selected = false;
        for (int i = 0; i < victories.Count; i++)
        {
            int nid = victories[i];
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nid);
            HotRouteKey key = HotRouteQuality.Capture(in node, in hotPolicy);
            if (!key.Won || !key.Survives)
                continue;
            if (!hasVictory || HotRouteQuality.IsBetter(in key, in bestVictoryKey, in hotPolicy, includeOptionalPotionCost: true))
            {
                hasVictory = true;
                bestVictoryId = nid;
                bestVictoryKey = key;
                selected = true;
            }
        }
        return selected;
    }

    private static bool IsBetterPassOutcome(
        in HotPassOutcome candidate,
        in HotPassOutcome current,
        in HotSearchPolicy hotPolicy)
    {
        HotRouteKey candidateKey = candidate.BestKey;
        bool candidateOk = candidate.HasBest
            && (HotPotionPolicy.SatisfiesHardConstraints(in candidateKey, in hotPolicy)
                || candidate.HardPotionConstraintBypassedByPrePlayVictory);
        if (!candidateOk)
            return false;

        HotRouteKey currentKey = current.BestKey;
        bool currentOk = current.HasBest
            && (HotPotionPolicy.SatisfiesHardConstraints(in currentKey, in hotPolicy)
                || current.HardPotionConstraintBypassedByPrePlayVictory);
        if (!currentOk)
            return true;

        if (candidate.HardPotionConstraintBypassedByPrePlayVictory != current.HardPotionConstraintBypassedByPrePlayVictory)
            return !candidate.HardPotionConstraintBypassedByPrePlayVictory;

        if (hotPolicy.HasCardPlayTargets && !candidateKey.Won && !currentKey.Won)
            return HotRouteQuality.IsBetterAcrossMembers(in candidateKey, in currentKey, in hotPolicy);

        if (candidateKey.Won || currentKey.Won)
            return HotRouteQuality.IsBetterAcrossMembers(in candidateKey, in currentKey, in hotPolicy);

        bool candidateEventDefeat = candidate.BoundaryReason == SearchBoundaryReason.EventDefeat;
        bool currentEventDefeat = current.BoundaryReason == SearchBoundaryReason.EventDefeat;
        if (candidateEventDefeat != currentEventDefeat
            && candidate.BoundaryReason != SearchBoundaryReason.None
            && current.BoundaryReason != SearchBoundaryReason.None)
        {
            return candidateEventDefeat;
        }

        if (candidate.HasCompletedTurnOngoing != current.HasCompletedTurnOngoing)
            return candidate.HasCompletedTurnOngoing;

        if (candidate.IsMidTurnFallback != current.IsMidTurnFallback)
            return !candidate.IsMidTurnFallback;

        if (candidate.HasCompletedTurnOngoing && candidateKey.Survives && currentKey.Survives
            && candidate.CompletedOngoingTurn != current.CompletedOngoingTurn)
        {
            return candidate.CompletedOngoingTurn > current.CompletedOngoingTurn;
        }

        return HotRouteQuality.IsBetterAcrossMembers(in candidateKey, in currentKey, in hotPolicy);
    }

    private static bool FindBestCompletedTurnOngoingReadOnly(
        List<int> nodes,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        out int bestId,
        out int bestTurn)
    {
        bestId = -1;
        bestTurn = -1;
        HotRouteKey bestKey = default;
        bool hasBest = false;
        UpdateBestCompletedTurnOngoing(
            nodes,
            nodeArena,
            in hotPolicy,
            ref bestId,
            ref bestKey,
            ref bestTurn,
            ref hasBest);
        return hasBest;
    }

    private static void UpdateBestCompletedTurnOngoing(
        List<int> nodes,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        ref int bestId,
        ref HotRouteKey bestKey,
        ref int bestTurn,
        ref bool hasBest)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            int nid = nodes[i];
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nid);
            HotRouteKey key = HotRouteQuality.Capture(in node, in hotPolicy);
            if (!key.Survives || !HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy))
                continue;

            int nodeTurn = node.Turn;
            if (!hasBest)
            {
                hasBest = true;
                bestId = nid;
                bestKey = key;
                bestTurn = nodeTurn;
                continue;
            }
            if (hotPolicy.HasCardPlayTargets)
            {
                if (HotRouteQuality.IsBetter(in key, in bestKey, in hotPolicy, includeOptionalPotionCost: true)
                    || (!HotRouteQuality.IsBetter(in bestKey, in key, in hotPolicy, includeOptionalPotionCost: true)
                        && nodeTurn > bestTurn))
                {
                    bestId = nid;
                    bestKey = key;
                    bestTurn = nodeTurn;
                }
                continue;
            }
            if (nodeTurn > bestTurn
                || (nodeTurn == bestTurn
                    && HotRouteQuality.IsBetter(in key, in bestKey, in hotPolicy, includeOptionalPotionCost: true)))
            {
                bestId = nid;
                bestKey = key;
                bestTurn = nodeTurn;
            }
        }
    }

    private static void UpdateBestOngoing(
        List<int> nodes,
        HotNodeArena nodeArena,
        in HotSearchPolicy hotPolicy,
        ref int bestId,
        ref HotRouteKey bestKey,
        ref bool hasBest)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            int nid = nodes[i];
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nid);
            HotRouteKey key = HotRouteQuality.Capture(in node, in hotPolicy);
            if (!HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy))
                continue;
            if (!hasBest || HotRouteQuality.IsBetter(in key, in bestKey, in hotPolicy, includeOptionalPotionCost: true))
            {
                hasBest = true;
                bestId = nid;
                bestKey = key;
            }
        }
    }

    private static SolverResult MaterializePassResult(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        HotNodeArena nodeArena,
        in HotPassOutcome pass,
        HotTranspositionTable tt,
        long totalExpanded,
        long totalTransitions,
        long totalChoices,
        long totalAllocated,
        TimeSpan totalElapsed,
        int potionHpSaved,
        int potionBranchesRejected,
        SearchBoundaryReason? boundaryReasonOverride = null)
    {
        HotMaterializeMetrics metrics = new(
            ExpandedNodes: pass.Stats.ExpandedParents,
            TotalExpandedNodes: totalExpanded,
            TransitionCount: pass.Stats.Transitions,
            TotalTransitionCount: totalTransitions,
            ChoiceBranchesEvaluated: pass.Stats.ChoiceBranches,
            TotalChoiceBranchesEvaluated: totalChoices,
            DuplicateCardBranchesPruned: pass.Stats.DuplicateCardsPruned,
            TranspositionBranchesPruned: pass.Stats.TranspositionPrunes,
            PrimaryIncumbentBranchesPruned: pass.Stats.IncumbentPrunes,
            PrimaryIncumbentUpdates: pass.PrimaryIncumbentUpdates,
            StandPatProbes: pass.Stats.StandPatProbes,
            EndTurnPrefixCaptures: pass.Stats.EndTurnPrefixCaptures,
            EndTurnPrefixReuses: pass.Stats.EndTurnPrefixReuses,
            ParallelExpansionWaves: pass.Stats.ParallelWaves,
            ParallelExpansionWorkItems: pass.Stats.ParallelWorkItems,
            MaxParallelExpansionConcurrency: pass.Stats.MaxConcurrency,
            TranspositionCount: pass.PeakTranspositionCount,
            TranspositionLimitBypasses: tt.LimitBypasses,
            StandPatCacheCount: pass.PeakStandPatCacheCount,
            SearchedTurns: pass.SearchedTurns,
            BoundaryReason: boundaryReasonOverride ?? ResolveEffectiveBoundaryReason(in pass),
            OnlyDeathRoutesFound: pass.OnlyDeathRoutes,
            WorkerAllocatedBytes: pass.Stats.WorkerAllocatedBytes,
            TotalWorkerAllocatedBytes: totalAllocated,
            Gen0Collections: pass.Gen0,
            Gen1Collections: pass.Gen1,
            Gen2Collections: pass.Gen2,
            GcPauseDuration: pass.GcPause,
            Elapsed: pass.Elapsed,
            TotalSearchElapsed: totalElapsed,
            PotionHpSaved: potionHpSaved,
            PotionHpRequired: pass.BestKey.OptionalPotionStrategicCost,
            PotionBranchesRejected: potionBranchesRejected,
            WasLosslesslyExhausted: pass.WasLosslesslyExhausted,
            StopReason: pass.StopReason);

        HotRouteKey passBestKey = pass.BestKey;
        return HotPlanMaterializer.Materialize(
            root,
            displayNames,
            battleDamage,
            policy,
            rootBundle,
            in hotPolicy,
            rootPotionCosts,
            nodeArena,
            pass.BestNodeId,
            in passBestKey,
            in metrics);
    }

    private static void AccumulatePassTotals(
        in HotPassOutcome pass,
        ref long totalExpanded,
        ref long totalTransitions,
        ref long totalChoices,
        ref long totalAllocated,
        ref int totalGen0,
        ref int totalGen1,
        ref int totalGen2,
        ref TimeSpan totalGcPause,
        ref int passCount,
        ref HotRolloutStats totalRolloutStats)
    {
        totalExpanded += pass.Stats.ExpandedParents;
        totalTransitions += pass.Stats.Transitions;
        totalChoices += pass.Stats.ChoiceBranches;
        totalAllocated += pass.Stats.WorkerAllocatedBytes;
        totalGen0 += pass.Gen0;
        totalGen1 += pass.Gen1;
        totalGen2 += pass.Gen2;
        totalGcPause += pass.GcPause;
        totalRolloutStats.RolloutCandidates += pass.RolloutStats.RolloutCandidates;
        totalRolloutStats.RolloutSteps += pass.RolloutStats.RolloutSteps;
        totalRolloutStats.RolloutVictoriesFound += pass.RolloutStats.RolloutVictoriesFound;
        totalRolloutStats.RolloutVictoriesPromoted += pass.RolloutStats.RolloutVictoriesPromoted;
        totalRolloutStats.RolloutCapacityDrops += pass.RolloutStats.RolloutCapacityDrops;
        totalRolloutStats.RolloutElapsedTicks += pass.RolloutStats.RolloutElapsedTicks;
        totalRolloutStats.RolloutAllocatedBytes += pass.RolloutStats.RolloutAllocatedBytes;
        passCount++;
    }

    private static void EmitRolloutDiagnostics(in HotRolloutStats stats, SearchPolicySnapshot policy)
    {
        if (stats.RolloutCandidates <= 0)
            return;

        string line = $"HOT_ROLLOUT candidates={stats.RolloutCandidates} steps={stats.RolloutSteps} " +
            $"wins_found={stats.RolloutVictoriesFound} wins_promoted={stats.RolloutVictoriesPromoted} " +
            $"cap_drops={stats.RolloutCapacityDrops} ms={stats.RolloutElapsedMilliseconds:F2} alloc_bytes={stats.RolloutAllocatedBytes}";
        if (policy.MeasurePhasePerformance)
            policy.Diagnostics.Info(line);
        else
            policy.Diagnostics.Debug(line);
    }

    internal static bool ExceedsPackedBudget(PackedStateArena arena, long actualStagedBytes,
        long byteLimit = HotParallelExpander.PackedStateByteLimit)
        => arena.TotalCommittedBytes + actualStagedBytes > byteLimit;

    private static void PruneNextTurnCandidatesMidTurn(
        List<int> nextTurnCandidates,
        HotNodeArena nodeArena,
        HotBeamRetention retention,
        int[] pruneBuf,
        in HotSearchPolicy hotPolicy,
        bool hasVictory,
        in HotRouteKey bestVictoryKey,
        int beamWidth,
        int earlyTurnBoundaryWidth,
        int turnLayer,
        int turnOffset,
        int turnsWithoutProgress,
        bool preferPotionBuckets,
        bool allowDeathSaveRescue,
        bool waterfallGiant,
        int triggerMultiplier,
        int minTrigger,
        bool canTrackZeroPaidPrefix,
        bool canTrackPaidPrefix,
        ref KeptNodeStampSet keptNodeSet,
        ref HotPassBoundLedger boundLedger,
        ref bool anyLossyTruncation,
        ref HotWaveStats stats,
        int maxPotionUses = -1,
        int maxOptionalPaidPotions = -1)
    {
        int tbWidth = (turnLayer <= 2 && KeepEarlyBeamWidth(hasVictory, in bestVictoryKey, in hotPolicy))
            ? earlyTurnBoundaryWidth
            : beamWidth;
        int trigger = Math.Max(tbWidth * triggerMultiplier, minTrigger);
        if (nextTurnCandidates.Count <= trigger)
            return;

        int target = Math.Min(pruneBuf.Length, Math.Max(tbWidth * 3, 1536));
        bool midTurnProtectBossOffense = hotPolicy.IsBossEncounter && (waterfallGiant
            ? !hasVictory
            : turnLayer + turnOffset >= BossLateSearchStartLayer);
        int pruned = retention.PruneLayer(
            CollectionsMarshal.AsSpan(nextTurnCandidates),
            nodeArena,
            target,
            pruneBuf.AsSpan(0, target),
            in hotPolicy,
            isTurnBoundary: true,
            preferPotionBuckets: preferPotionBuckets,
            useRolloutScores: false,
            turnLayer: turnLayer,
            allowDeathSaveRescue: allowDeathSaveRescue,
            protectBossOffense: midTurnProtectBossOffense,
            isPreRolloutShortlist: true);
        if (pruned < nextTurnCandidates.Count)
        {
            anyLossyTruncation = true;
            stats.HitBeamLimit = true;
            RecordDroppedNodesFromPrune(
                CollectionsMarshal.AsSpan(nextTurnCandidates),
                pruneBuf.AsSpan(0, pruned),
                nodeArena,
                in hotPolicy,
                canTrackZeroPaidPrefix,
                canTrackPaidPrefix,
                ref keptNodeSet,
                ref boundLedger,
                maxPotionUses,
                maxOptionalPaidPotions);
            nextTurnCandidates.Clear();
            for (int i = 0; i < pruned; i++)
                nextTurnCandidates.Add(pruneBuf[i]);
        }
    }

    internal static bool CompactPackedStates(
        HotNodeArena nodeArena,
        ref PackedStateArena mainStateArena,
        ref PackedStateArena compactStateArena,
        HotTranspositionTable tt,
        HotParallelExpander expander,
        ref HotWaveStats stats,
        ref int peakTranspositionCount,
        ref int peakStandPatCacheCount,
        ReadOnlySpan<int> frontier,
        ReadOnlySpan<int> nextTurn = default,
        ReadOnlySpan<int> parentTail = default,
        ReadOnlySpan<int> bossTurnRoots = default,
        int bossSetupRoot = -1,
        ReadOnlySpan<int> nextStep = default,
        bool skipWithoutReclaim = false,
        bool preserveTt = false)
    {
        long liveBytes = nodeArena.MarkPackedStates(frontier)
            + nodeArena.MarkPackedStates(nextTurn)
            + nodeArena.MarkPackedStates(parentTail)
            + nodeArena.MarkPackedStates(bossTurnRoots)
            + nodeArena.MarkPackedStates(nextStep);
        if (bossSetupRoot >= 0)
        {
            ReadOnlySpan<int> setupRoot = stackalloc int[1] { bossSetupRoot };
            liveBytes += nodeArena.MarkPackedStates(setupRoot);
        }
        if (skipWithoutReclaim && liveBytes >= mainStateArena.TotalCommittedBytes)
        {
            nodeArena.MovePackedStates(mainStateArena, compactStateArena, move: false);
            return false;
        }

        peakTranspositionCount = Math.Max(peakTranspositionCount, tt.ActiveEntryCount);
        peakStandPatCacheCount = Math.Max(peakStandPatCacheCount, expander.StandPatCacheCount);
        if (!preserveTt)
            tt.ResetForNextPass();
        expander.ClearStandPatCache();
        compactStateArena.PrepareAdditionalBytes(liveBytes);
        nodeArena.MovePackedStates(mainStateArena, compactStateArena, move: true);
        if (preserveTt)
            tt.RelocateHandles(nodeArena);
        stats.CompactionLiveBytesCopied += liveBytes;
        stats.CompactionBytesReclaimed += mainStateArena.TotalCommittedBytes - liveBytes;
        long combinedPackedBytes = mainStateArena.TotalCommittedBytes + liveBytes;
        if (combinedPackedBytes > stats.PeakCompactionCombinedPackedBytes)
            stats.PeakCompactionCombinedPackedBytes = combinedPackedBytes;
        if (mainStateArena.TotalCommittedBytes > stats.PeakPackedStateBytes)
            stats.PeakPackedStateBytes = mainStateArena.TotalCommittedBytes;
        mainStateArena.Reset();
        (mainStateArena, compactStateArena) = (compactStateArena, mainStateArena);
        return true;
    }

    private static void ResetSearchStateForNextPass(
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        PackedStateArena compactStateArena,
        HotTranspositionTable tt,
        HotParallelExpander expander)
    {
        nodeArena.Reset(retainChunks: true);
        mainStateArena.Reset();
        compactStateArena.Reset();
        tt.ResetForNextPass();
        expander.ClearStandPatCache();
    }

    private static int ResolveInitialBeamWidth(int configuredBeamWidth, in HotSearchPolicy policy)
    {
        int width = Math.Clamp(configuredBeamWidth, 4, HotSearchConstants.MaxBeamWidth);
        if (policy.IsActEndingBoss && width < 45)
            width = 45;
        return width;
    }

    private static int ResolveWidenedBeamWidth(int baseBeamWidth)
    {
        int safeBase = Math.Clamp(baseBeamWidth, 4, HotSearchConstants.MaxBeamWidth);
        long doubled = (long)safeBase * 2L;
        int widened = (int)Math.Min((long)HotSearchConstants.MaxBeamWidth, doubled);
        return Math.Max(safeBase, widened);
    }

    private static int ResolveStagePotionBeamWidth(int stageBeamWidth)
    {
        int safeBase = Math.Clamp(stageBeamWidth, 4, HotSearchConstants.MaxBeamWidth);
        long scaled = ((long)safeBase * 5L) / 4L;
        int width = (int)Math.Min((long)HotSearchConstants.MaxBeamWidth, scaled);
        return Math.Max(safeBase, width);
    }

    private static int ResolveEffectiveDop(SearchPolicySnapshot policy)
    {
        if (policy.DetailedDiagnostics)
            return 1;
        int maxDop = Math.Max(1, Math.Min(HotSearchConstants.MaximumSearchMaxDegreeOfParallelism, Environment.ProcessorCount));
        return Math.Clamp(policy.MaxDegreeOfParallelism, 1, maxDop);
    }

    private static SearchBoundaryReason ResolveEffectiveBoundaryReason(
        in HotPassOutcome pass,
        SearchBoundaryReason escalationBoundary = SearchBoundaryReason.None,
        bool overallTimeExpired = false,
        bool overallNodeLimitReached = false)
    {
        if (pass.BestKey.IsEventDefeat)
            return SearchBoundaryReason.EventDefeat;

        if (pass.BoundaryReason != SearchBoundaryReason.None)
            return pass.BoundaryReason;

        if (overallTimeExpired || escalationBoundary == SearchBoundaryReason.TimeLimit)
            return SearchBoundaryReason.TimeLimit;

        if (overallNodeLimitReached || escalationBoundary == SearchBoundaryReason.NodeLimit)
            return SearchBoundaryReason.NodeLimit;

        if (!pass.HasVictory && !pass.OnlyDeathRoutes)
            return SearchBoundaryReason.TurnLimit;

        return SearchBoundaryReason.None;
    }

    private static bool IsCleanTheftRecovery(in HotRouteKey key, in HotSearchPolicy policy)
        => policy.TheftPolicy != SolverTheftPolicy.PreserveResources
            || (key.OutstandingStolen == 0 && !key.ForfeitsGold);

    private static bool KeepEarlyBeamWidth(
        bool hasVictory,
        in HotRouteKey bestVictoryKey,
        in HotSearchPolicy hotPolicy)
        => !hasVictory
            || bestVictoryKey.ProjectedBattleHpLost > 0
            || bestVictoryKey.StrategicHpDeficit > 0
            || bestVictoryKey.OptionalPaidPotionCount > 0
            || bestVictoryKey.DeathSaveUseCount > 0
            || !IsCleanTheftRecovery(in bestVictoryKey, in hotPolicy)
            || hotPolicy.HasPotentialGrowthUpside
            || (hotPolicy.HasAnyStrategyTargets && !bestVictoryKey.AllStrategyTargetsSatisfied);

    private static int ResolveEffectiveMaxCardBranches(int configuredMaxCardBranches)
        => configuredMaxCardBranches >= 32 && configuredMaxCardBranches < 64
            ? 64
            : configuredMaxCardBranches;

    private static bool HasExceededPostVictoryTurnCap(
        bool hasVictory,
        in HotRouteKey bestVictoryKey,
        int nextTurnNumber,
        in HotSearchPolicy hotPolicy,
        bool allowPaidOptionalPotions)
    {
        if (!hasVictory || bestVictoryKey.CombatEndedTurn == int.MaxValue)
            return false;

        bool unsatisfiedStrategyTargets = hotPolicy.HasAnyStrategyTargets
            && !bestVictoryKey.AllStrategyTargetsSatisfied;

        bool canHealOrGrow = hotPolicy.HasAnyHealOrUnknownGeneration
            || hotPolicy.HasPotentialGrowthUpside
            || unsatisfiedStrategyTargets
            || (allowPaidOptionalPotions
                && (hotPolicy.HasPaidHealPotion || hotPolicy.HasPaidFruitJuice || hotPolicy.HasPaidEntropicBrew || hotPolicy.HasForcedEntropicBrew))
            || bestVictoryKey.DeathSaveUseCount > 0
            || (hotPolicy.TheftPolicy == SolverTheftPolicy.PreserveResources
                && (bestVictoryKey.OutstandingStolen > 0 || bestVictoryKey.ForfeitsGold));

        // Only apply the tight T*+1 cutoff when the best victory is completely lossless (0 persistent deficit,
        // 0 raw battle HP lost, 0 optional paid potion cost) and no heal/growth/recovery remains.
        // When raw battle HP was lost even if absorbed by BurningBlood / RunEnding (StrategicHpDeficit == 0),
        // allow T*+3 on Elite/Boss (T*+2 on normal monsters) so cleaner lower-raw-HP wins are explored;
        // when strategy targets remain unsatisfied, allow a tightly bounded post-victory stall window;
        // once AllStrategyTargetsSatisfied becomes true, stop widening immediately.
        bool tookPersistentDamage = bestVictoryKey.HasCentiPrecision
            ? bestVictoryKey.NetPersistentHpDeltaCenti < 0
            : bestVictoryKey.StrategicHpDeficit > 0;
        bool tookRawBattleHpLoss = bestVictoryKey.ProjectedBattleHpLost > 0;
        bool spentOptionalPaidPotion = bestVictoryKey.NetPotionOpportunityCostCenti > 0
            || bestVictoryKey.OptionalPaidPotionCount > 0;

        int maxPostVictoryTurn;
        if (unsatisfiedStrategyTargets)
        {
            int strategyMargin = hotPolicy.HasRelicTargets ? 5 : 4;
            int strategyFloor = hotPolicy.HasRelicTargets ? 10 : 9;
            maxPostVictoryTurn = Math.Max(bestVictoryKey.CombatEndedTurn + strategyMargin, strategyFloor);
        }
        else if (spentOptionalPaidPotion || (tookPersistentDamage && bestVictoryKey.ProjectedBattleHpLost - hotPolicy.BattleHpLostSoFar >= 10))
        {
            maxPostVictoryTurn = Math.Max(bestVictoryKey.CombatEndedTurn + 6, 12);
        }
        else if (canHealOrGrow || tookPersistentDamage)
        {
            maxPostVictoryTurn = Math.Max(bestVictoryKey.CombatEndedTurn + 4, 8);
        }
        else
        {
            int postVictoryMargin = tookRawBattleHpLoss
                ? ((hotPolicy.IsEliteEncounter || hotPolicy.IsBossEncounter) ? 3 : 2)
                : 1;
            maxPostVictoryTurn = bestVictoryKey.CombatEndedTurn + postVictoryMargin;
        }

        return nextTurnNumber > maxPostVictoryTurn;
    }

    /// <summary>
    /// Internal test helper for deterministic Suffix LNS unit verification: runs a single beam pass
    /// and returns both the materialized <see cref="SolverResult"/> and its raw <see cref="HotStepTrace"/>.
    /// </summary>
    internal static SolverResult SolveSingleBeamWithTrace(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        out HotStepTrace trace,
        out HotRouteKey bestKey)
    {
        Stopwatch requestClock = Stopwatch.StartNew();
        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootPotionCosts = HotPotionPolicy.BuildRootSlotCosts(
            root, in rootState, rootBundle.Rules, policy.PotionStrategy.Thresholds);
        HotSearchPolicy hotPolicy = new(root, battleDamage, policy, rootBundle.Rules, in rootState, rootPotionCosts);
        HotEvalLookup evalLookup = new(rootBundle.Rules);

        long softBudgetMs = Math.Max(1L, policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds);
        int maxNodes = Math.Max(1, policy.Profile.MaxExpandedNodes);
        HotSearchBudget budget = new(requestClock, softBudgetMs, CancellationToken.None);
        int dop = ResolveEffectiveDop(policy);

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(hotPolicy.TranspositionEntryLimit);
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(dop) { MeasurePhasePerformance = policy.MeasurePhasePerformance };
        using HotRolloutEvaluator? rolloutEvaluator = policy.EnableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(dop, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);

        try
        {
            bool isDisabledMode = hotPolicy.EffectivePotionPolicy == SolverPotionPolicy.Disabled;
            bool allowPaidOptional = !isDisabledMode;
            bool allowZeroCostOptional = !isDisabledMode;
            bool allowForced = hotPolicy.HasForcedDirectives;
            int beamWidth = ResolveInitialBeamWidth(policy.Profile.BeamWidth, in hotPolicy);
            if (allowForced)
                beamWidth = ResolveStagePotionBeamWidth(beamWidth);
            bool disableTt = (policy.TranspositionPruningDisabledMask & 1) != 0;
            HotIncumbentBound incumbent = HotIncumbentBound.None;

            HotPassOutcome pass = RunBeamPass(
                rootBundle, in hotPolicy, in evalLookup, rootPotionCosts, policy.Profile, budget,
                nodeArena, ref mainStateArena, ref compactStateArena, tt, retention, expander, rolloutEvaluator,
                beamWidth, maxNodes, allowPaidOptional, allowZeroCostOptional, allowForced, -1, disableTt,
                HotEvalMode.Balanced,
                allowPaidOptional && (hotPolicy.PaidOptionalPotionCount > 0 || (hotPolicy.HasForcedEntropicBrew && !hotPolicy.HasSozu)),
                ref incumbent,
                progressCallback: null, phaseLabel: "test", reviewedOffset: 0,
                enableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts, rolloutHorizonTurns: Stage1RolloutHorizon);

            trace = pass.HasBest && pass.BestNodeId >= 0
                ? HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, hotPolicy.StartTurnNumber)
                : default;
            bestKey = pass.BestKey;
            return MaterializePassResult(
                root, displayNames, battleDamage, policy, rootBundle, in hotPolicy, rootPotionCosts,
                nodeArena, in pass, tt, pass.Stats.ExpandedParents, pass.Stats.Transitions,
                pass.Stats.ChoiceBranches, pass.Stats.WorkerAllocatedBytes, requestClock.Elapsed, 0, 0);
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    /// <summary>
    /// Internal test helper for zero-RNG synthetic <see cref="HotRootBundle"/> verification without live game runtime:
    /// executes a full beam + turn-boundary rollout pass and extracts the winning/best <see cref="HotStepTrace"/>.
    /// </summary>
    internal static HotPassOutcome RunSyntheticBeamPassForTest(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        int beamWidth,
        int maxNodes,
        int dop,
        bool enableTurnBoundaryRollouts,
        out HotStepTrace trace)
    {
        Stopwatch requestClock = Stopwatch.StartNew();
        HotEvalLookup evalLookup = new(rootBundle.Rules);
        short[] rootPotionCosts = [];
        SolverSearchProfile profile = SolverSearchProfile.Wide(beamWidth, maxNodes);
        HotSearchBudget budget = new(requestClock, 30_000L, CancellationToken.None);
        int effectiveDop = Math.Clamp(dop, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(Math.Max(4096, hotPolicy.TranspositionEntryLimit));
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(effectiveDop);
        using HotRolloutEvaluator? rolloutEvaluator = enableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(effectiveDop, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);
        try
        {
            HotIncumbentBound incumbent = HotIncumbentBound.None;
            HotPassOutcome pass = RunBeamPass(
                rootBundle,
                in hotPolicy,
                in evalLookup,
                rootPotionCosts,
                profile,
                budget,
                nodeArena,
                ref mainStateArena,
                ref compactStateArena,
                tt,
                retention,
                expander,
                rolloutEvaluator,
                beamWidth: beamWidth,
                maxNodesForPass: maxNodes,
                allowPaidOptionalPotions: false,
                allowZeroCostOptionalPotions: false,
                allowForcedPotions: false,
                maxPotionUses: 0,
                disableTt: false,
                evalMode: HotEvalMode.Balanced,
                preferPotionBuckets: false,
                ref incumbent,
                progressCallback: null,
                phaseLabel: "synthetic-test",
                reviewedOffset: 0,
                enableTurnBoundaryRollouts: enableTurnBoundaryRollouts,
                rolloutHorizonTurns: Stage1RolloutHorizon,
                enableEnhancedRetention: true);

            trace = pass.HasBest && pass.BestNodeId >= 0
                ? HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, hotPolicy.StartTurnNumber)
                : default;
            return pass;
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    /// <summary>
    /// Internal test helper for deterministic Suffix LNS verification: replays <paramref name="prefixStepCount"/>
    /// steps from T0, runs a single checkpoint-rooted suffix beam pass, verifies the joined route from T0,
    /// and materializes the verified full-combat <see cref="SolverResult"/>.
    /// </summary>
    internal static bool TrySolveSuffixFromPrefixForTest(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        in HotStepTrace prefixSourceTrace,
        int prefixStepCount,
        bool allowAdditionalPaidPotions,
        out HotSuffixCheckpointSeed seed,
        out HotRouteKey suffixPassKey,
        out HotRouteKey verifiedKey,
        out HotStepTrace joinedTrace,
        out SolverResult? materialized)
    {
        seed = default;
        suffixPassKey = default;
        verifiedKey = default;
        joinedTrace = default;
        materialized = null;

        Stopwatch requestClock = Stopwatch.StartNew();
        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootPotionCosts = HotPotionPolicy.BuildRootSlotCosts(
            root, in rootState, rootBundle.Rules, policy.PotionStrategy.Thresholds);
        HotSearchPolicy hotPolicy = new(root, battleDamage, policy, rootBundle.Rules, in rootState, rootPotionCosts);
        HotEvalLookup evalLookup = new(rootBundle.Rules);

        if (!HotSuffixLns.TryReplayPrefixCheckpoint(
                rootBundle, in hotPolicy, rootPotionCosts, in prefixSourceTrace, prefixStepCount, 1, out seed))
        {
            return false;
        }

        long softBudgetMs = Math.Max(1L, policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds);
        int maxNodes = Math.Max(1, policy.Profile.MaxExpandedNodes);
        HotSearchBudget budget = new(requestClock, softBudgetMs, CancellationToken.None);
        int dop = ResolveEffectiveDop(policy);

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(hotPolicy.TranspositionEntryLimit);
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(dop) { MeasurePhasePerformance = policy.MeasurePhasePerformance };
        using HotRolloutEvaluator? rolloutEvaluator = policy.EnableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(dop, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);

        try
        {
            bool optional = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
            bool forced = hotPolicy.HasForcedDirectives;
            bool hasRemainingPaid = (hotPolicy.PaidOptionalSlotMask & ~seed.PotionMask) != 0
                || seed.State.CombatGeneratedPotionMask != 0
                || ((hotPolicy.HasAlchemizeInDeck || hotPolicy.HasForcedEntropicBrew) && !hotPolicy.HasSozu);
            bool allowPaid = allowAdditionalPaidPotions && optional && hasRemainingPaid;
            int beamWidth = ResolveInitialBeamWidth(policy.Profile.BeamWidth, in hotPolicy);
            bool disableTt = (policy.TranspositionPruningDisabledMask & 1) != 0;
            HotIncumbentBound incumbent = HotIncumbentBound.None;

            HotPassOutcome pass = RunBeamPass(
                rootBundle, in hotPolicy, in evalLookup, rootPotionCosts, policy.Profile, budget,
                nodeArena, ref mainStateArena, ref compactStateArena, tt, retention, expander, rolloutEvaluator,
                beamWidth, maxNodes, allowPaid, optional, forced, -1, disableTt,
                HotEvalMode.Balanced, allowPaid, ref incumbent,
                progressCallback: null, phaseLabel: "test-suffix", reviewedOffset: 0,
                enableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts, rolloutHorizonTurns: Stage2RolloutHorizon,
                checkpointSeed: seed);

            suffixPassKey = pass.BestKey;
            if (!pass.HasBest || pass.BestNodeId < 0)
                return false;

            HotStepTrace suffixTrace = HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, seed.CheckpointTurn);
            if (suffixTrace.IsEmpty)
                return false;

            joinedTrace = HotStepTrace.Concat(in prefixSourceTrace, seed.PrefixStepCount, in suffixTrace);
            if (!HotSuffixLns.TryVerifyJoinedRouteFromRoot(
                    rootBundle, in hotPolicy, in evalLookup, rootPotionCosts, in joinedTrace, HotEvalMode.Balanced,
                    in suffixPassKey, out verifiedKey))
            {
                return false;
            }

            HotMaterializeMetrics metrics = new(
                ExpandedNodes: pass.Stats.ExpandedParents,
                TotalExpandedNodes: pass.Stats.ExpandedParents,
                TransitionCount: pass.Stats.Transitions,
                TotalTransitionCount: pass.Stats.Transitions,
                ChoiceBranchesEvaluated: pass.Stats.ChoiceBranches,
                TotalChoiceBranchesEvaluated: pass.Stats.ChoiceBranches,
                DuplicateCardBranchesPruned: pass.Stats.DuplicateCardsPruned,
                TranspositionBranchesPruned: pass.Stats.TranspositionPrunes,
                PrimaryIncumbentBranchesPruned: pass.Stats.IncumbentPrunes,
                PrimaryIncumbentUpdates: pass.PrimaryIncumbentUpdates,
                StandPatProbes: pass.Stats.StandPatProbes,
                EndTurnPrefixCaptures: pass.Stats.EndTurnPrefixCaptures,
                EndTurnPrefixReuses: pass.Stats.EndTurnPrefixReuses,
                ParallelExpansionWaves: pass.Stats.ParallelWaves,
                ParallelExpansionWorkItems: pass.Stats.ParallelWorkItems,
                MaxParallelExpansionConcurrency: pass.Stats.MaxConcurrency,
                TranspositionCount: pass.PeakTranspositionCount,
                TranspositionLimitBypasses: tt.LimitBypasses,
                StandPatCacheCount: pass.PeakStandPatCacheCount,
                SearchedTurns: Math.Max(1, (int)verifiedKey.RouteTurn - hotPolicy.StartTurnNumber + 1),
                BoundaryReason: verifiedKey.Won ? SearchBoundaryReason.None : ResolveEffectiveBoundaryReason(in pass),
                OnlyDeathRoutesFound: pass.OnlyDeathRoutes,
                WorkerAllocatedBytes: pass.Stats.WorkerAllocatedBytes,
                TotalWorkerAllocatedBytes: pass.Stats.WorkerAllocatedBytes,
                Gen0Collections: pass.Gen0,
                Gen1Collections: pass.Gen1,
                Gen2Collections: pass.Gen2,
                GcPauseDuration: pass.GcPause,
                Elapsed: pass.Elapsed,
                TotalSearchElapsed: requestClock.Elapsed,
                PotionHpSaved: 0,
                PotionHpRequired: verifiedKey.OptionalPotionStrategicCost,
                PotionBranchesRejected: 0,
                WasLosslesslyExhausted: false,
                StopReason: pass.StopReason);

            materialized = HotPlanMaterializer.MaterializeFromSteps(
                root, displayNames, battleDamage, policy, rootBundle, in hotPolicy, rootPotionCosts,
                joinedTrace.Actions, joinedTrace.Choices, in verifiedKey, in metrics);
            return true;
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    internal static bool TrySolveSyntheticHotRootForTest(
        HotRootBundle rootBundle,
        int beamWidth,
        int maxNodes,
        bool enableTurnBoundaryRollouts,
        out HotStepTrace trace,
        out HotRouteKey bestKey)
    {
        trace = default;
        bestKey = default;

        CombatHotState rootState = rootBundle.RootState;
        HotSearchPolicy hotPolicy = new(in rootState);
        HotEvalLookup evalLookup = new(rootBundle.Rules);
        short[] rootPotionCosts = [];
        SolverSearchProfile profile = SolverSearchProfile.Default with
        {
            BeamWidth = beamWidth,
            MaxExpandedNodes = maxNodes,
            SoftTimeBudgetMilliseconds = 5_000,
        };
        Stopwatch clock = Stopwatch.StartNew();
        HotSearchBudget budget = new(clock, 5_000L, CancellationToken.None);

        using HotNodeArena nodeArena = new();
        using HotTranspositionTable tt = new(hotPolicy.TranspositionEntryLimit);
        using HotBeamRetention retention = new();
        using HotParallelExpander expander = new(1);
        using HotRolloutEvaluator? rolloutEvaluator = enableTurnBoundaryRollouts
            ? new HotRolloutEvaluator(1, expander.Workers)
            : null;
        PackedStateArena mainStateArena = new(MainStateArenaPayloadBytes);
        PackedStateArena compactStateArena = new(MainStateArenaPayloadBytes);

        try
        {
            HotIncumbentBound incumbent = HotIncumbentBound.None;
            HotPassOutcome pass = RunBeamPass(
                rootBundle,
                in hotPolicy,
                in evalLookup,
                rootPotionCosts,
                profile,
                budget,
                nodeArena,
                ref mainStateArena,
                ref compactStateArena,
                tt,
                retention,
                expander,
                rolloutEvaluator,
                beamWidth,
                maxNodesForPass: maxNodes,
                allowPaidOptionalPotions: false,
                allowZeroCostOptionalPotions: false,
                allowForcedPotions: false,
                maxPotionUses: 0,
                disableTt: false,
                evalMode: HotEvalMode.Balanced,
                preferPotionBuckets: false,
                ref incumbent,
                progressCallback: null,
                phaseLabel: "test-synthetic",
                reviewedOffset: 0,
                enableTurnBoundaryRollouts: enableTurnBoundaryRollouts,
                rolloutHorizonTurns: Stage1RolloutHorizon);

            if (!pass.HasBest || pass.BestNodeId < 0)
                return false;

            bestKey = pass.BestKey;
            trace = HotStepTrace.ExtractFromArena(nodeArena, pass.BestNodeId, hotPolicy.StartTurnNumber);
            return true;
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }
}
