namespace CombatSolver;

internal enum ReplanCause
{
    InitialSearch,
    StateMismatch,
    ManualDivergence,
    ContinuationMissing,
    DeploymentDrift,
    PlanExhausted,
    ExplicitRequest,
}

/// <summary>
/// Tracks player-owned combat inputs and solver-completed turns independently of
/// <see cref="WorldlineAnchorTracker"/> so continuation misses and explicit replans
/// classify manual divergence accurately even when no worldline anchor exists,
/// an anchor was invalidated, or an earlier turn already diverged.
/// </summary>
internal sealed class ReplanDivergenceTracker
{
    private long _inputSequence;
    private long _lastPlayerInputSequence;
    private long _routeBaselineInputSequence;
    private int? _lastSolverCompletedTurn;

    public long CurrentInputSequence => _inputSequence;
    public long LastPlayerInputSequence => _lastPlayerInputSequence;
    public long RouteBaselineInputSequence => _routeBaselineInputSequence;
    public int? LastSolverCompletedTurn => _lastSolverCompletedTurn;

    public void ObserveInput(string origin)
    {
        long sequence = ++_inputSequence;
        if (string.Equals(origin, "player", StringComparison.Ordinal))
            _lastPlayerInputSequence = sequence;
    }

    public void RecordValidatedRoute(long rootCaptureInputSequence)
    {
        if (rootCaptureInputSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(rootCaptureInputSequence));
        _routeBaselineInputSequence = rootCaptureInputSequence;
    }

    public void RecordSolverTurnCompleted(int turn)
    {
        if (turn < 1)
            throw new ArgumentOutOfRangeException(nameof(turn));
        _lastSolverCompletedTurn = turn;
    }

    public bool HasPlayerInputSinceValidatedRoute()
        => _lastPlayerInputSequence > _routeBaselineInputSequence;

    public bool WasPreviousTurnCompletedBySolver(int currentTurn)
        => currentTurn <= 1 || _lastSolverCompletedTurn == currentTurn - 1;

    public bool HasPlayerDivergedAtTurnStart(int currentTurn)
        => HasPlayerInputSinceValidatedRoute() || !WasPreviousTurnCompletedBySolver(currentTurn);

    public ReplanCause ClassifyContinuationMiss(int currentTurn, bool hasExpectedContinuation)
        => HasPlayerDivergedAtTurnStart(currentTurn)
            ? ReplanCause.ManualDivergence
            : hasExpectedContinuation
                ? ReplanCause.StateMismatch
                : ReplanCause.ContinuationMissing;

    public bool ShouldEstablishCompleteProjectionBaseline(ReplanCause cause, bool hasCompleteProjection)
        => cause != ReplanCause.ManualDivergence && hasCompleteProjection;

    public ReplanCause ClassifyExplicitRequest(bool hasPreviousResult, bool liveStateChanged)
        => hasPreviousResult && liveStateChanged && HasPlayerInputSinceValidatedRoute()
            ? ReplanCause.ManualDivergence
            : ReplanCause.ExplicitRequest;
}
