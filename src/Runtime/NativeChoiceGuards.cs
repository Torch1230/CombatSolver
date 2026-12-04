namespace CombatSolver;

internal enum NativeChoiceSurfaceKind
{
    ChooseCard,
    SimpleGrid,
    CombatPile,
    Hand,
    HandUpgrade,
}

internal enum NativeChoiceSurfaceState
{
    ExpectedVisible,
    CoveredByOtherOverlay,
    Missing,
}

internal enum NativeChoiceOcclusionReason
{
    None,
    Map,
    Capstone,
    Modal,
    InspectCard,
    InspectRelic,
    Feedback,
    OverlayStack,
    Peek,
}

internal readonly record struct NativeChoiceSurfaceObservation(
    bool IsHandSurface,
    bool SurfacePresent,
    bool SurfaceIsTopOfOverlayStack,
    bool SurfaceVisibleInTree,
    bool SurfacePeeking,
    bool HasOtherOverlayOnStack,
    NativeChoiceOcclusionReason GlobalOcclusion);

internal readonly record struct NativeChoiceSurfaceAssessment(
    NativeChoiceSurfaceState State,
    NativeChoiceOcclusionReason OcclusionReason);

internal readonly record struct NativeChoiceLockedSurfaceAssessment(
    bool IsFatalMismatch,
    NativeChoiceSurfaceState State,
    NativeChoiceOcclusionReason OcclusionReason);

internal sealed class NativeChoiceWaitBudget
{
    public const long DefaultTimeoutMilliseconds = 30_000;

    private long _lastObservedAt;
    private long _remainingMilliseconds;

    public NativeChoiceWaitBudget(long startedAt, long timeoutMilliseconds = DefaultTimeoutMilliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMilliseconds);
        _lastObservedAt = startedAt;
        _remainingMilliseconds = timeoutMilliseconds;
    }

    public long RemainingMilliseconds => Math.Max(0L, _remainingMilliseconds);

    /// <summary>
    /// Advances the wait budget to <paramref name="observedAt"/>.
    /// Time spent in <see cref="NativeChoiceSurfaceState.CoveredByOtherOverlay"/> is paused
    /// so player inspection (Map / Deck / Pile / Pause / Modal / Inspect / Peek) never burns
    /// the 30-second surface timeout. When <paramref name="chargeWhenVisible"/> is true
    /// (commit-phase waits), unoccluded <see cref="NativeChoiceSurfaceState.ExpectedVisible"/>
    /// waiting still deducts budget so an unready surface still times out cleanly.
    /// </summary>
    public bool AdvanceAndIsExpired(
        NativeChoiceSurfaceState state,
        long observedAt,
        bool chargeWhenVisible = false)
    {
        if (observedAt < _lastObservedAt)
            throw new ArgumentOutOfRangeException(nameof(observedAt));
        long elapsed = observedAt - _lastObservedAt;
        _lastObservedAt = observedAt;
        if (state == NativeChoiceSurfaceState.Missing
            || (chargeWhenVisible && state == NativeChoiceSurfaceState.ExpectedVisible))
        {
            _remainingMilliseconds -= elapsed;
        }
        return _remainingMilliseconds <= 0;
    }
}

/// <summary>
/// Enforces a single process-frame settle window after transitioning from temporary player
/// occlusion (<see cref="NativeChoiceSurfaceState.CoveredByOtherOverlay"/>) back to
/// <see cref="NativeChoiceSurfaceState.ExpectedVisible"/> so restored nodes and buttons finish
/// re-enabling before automated input is emitted. Adds zero frames on the unoccluded fast path.
/// </summary>
internal struct NativeChoiceOcclusionSettleGate
{
    private bool _wasOccluded;

    public bool WasOccluded => _wasOccluded;

    public bool ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState state)
    {
        if (state == NativeChoiceSurfaceState.CoveredByOtherOverlay)
        {
            _wasOccluded = true;
            return false;
        }
        if (state == NativeChoiceSurfaceState.ExpectedVisible && _wasOccluded)
        {
            _wasOccluded = false;
            return true;
        }
        return false;
    }
}

internal static class NativeChoiceGuards
{
    public const ulong ChooseCardMinimumOpenMilliseconds = 350;
    public const long HandCardHolderRetryMilliseconds = 2_000;

    public static NativeChoiceSurfaceAssessment AssessUnlockedSurface(
        NativeChoiceSurfaceObservation observation)
    {
        NativeChoiceOcclusionReason occlusion = ResolveOcclusionReason(observation, allowOtherOverlayWhenMissing: true);
        if (occlusion != NativeChoiceOcclusionReason.None)
            return new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, occlusion);

        bool expectedVisible = observation.SurfacePresent
            && observation.SurfaceVisibleInTree
            && (observation.IsHandSurface || observation.SurfaceIsTopOfOverlayStack);
        return expectedVisible
            ? new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.ExpectedVisible, NativeChoiceOcclusionReason.None)
            : new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.Missing, NativeChoiceOcclusionReason.None);
    }

    public static NativeChoiceLockedSurfaceAssessment AssessLockedSurface(
        NativeChoiceSurfaceObservation observation,
        bool surfaceLive,
        bool requestPending,
        bool handSelectionValid)
    {
        if (!surfaceLive
            || !requestPending
            || (observation.IsHandSurface ? !handSelectionValid : !observation.SurfacePresent))
        {
            return new NativeChoiceLockedSurfaceAssessment(
                IsFatalMismatch: true,
                NativeChoiceSurfaceState.Missing,
                NativeChoiceOcclusionReason.None);
        }

        NativeChoiceOcclusionReason occlusion = ResolveOcclusionReason(observation, allowOtherOverlayWhenMissing: false);
        if (occlusion != NativeChoiceOcclusionReason.None)
        {
            return new NativeChoiceLockedSurfaceAssessment(
                IsFatalMismatch: false,
                NativeChoiceSurfaceState.CoveredByOtherOverlay,
                occlusion);
        }

        bool expectedVisible = observation.SurfaceVisibleInTree
            && (observation.IsHandSurface || observation.SurfaceIsTopOfOverlayStack);
        return expectedVisible
            ? new NativeChoiceLockedSurfaceAssessment(
                IsFatalMismatch: false,
                NativeChoiceSurfaceState.ExpectedVisible,
                NativeChoiceOcclusionReason.None)
            : new NativeChoiceLockedSurfaceAssessment(
                IsFatalMismatch: false,
                NativeChoiceSurfaceState.Missing,
                NativeChoiceOcclusionReason.None);
    }

    private static NativeChoiceOcclusionReason ResolveOcclusionReason(
        NativeChoiceSurfaceObservation observation,
        bool allowOtherOverlayWhenMissing)
    {
        if (observation.GlobalOcclusion != NativeChoiceOcclusionReason.None)
            return observation.GlobalOcclusion;
        if (observation.IsHandSurface)
        {
            if (observation.HasOtherOverlayOnStack)
                return NativeChoiceOcclusionReason.OverlayStack;
        }
        else
        {
            if (observation.SurfacePresent && !observation.SurfaceIsTopOfOverlayStack)
                return NativeChoiceOcclusionReason.OverlayStack;
            if (allowOtherOverlayWhenMissing && !observation.SurfacePresent && observation.HasOtherOverlayOnStack)
                return NativeChoiceOcclusionReason.OverlayStack;
        }
        if (observation.SurfacePresent && observation.SurfacePeeking)
            return NativeChoiceOcclusionReason.Peek;
        return NativeChoiceOcclusionReason.None;
    }

    public static bool ComputeRequiresSurface(
        NativeChoiceSurfaceKind surface,
        int optionCount,
        int requestedMinSelect,
        bool requireManualConfirmation)
        => surface switch
        {
            NativeChoiceSurfaceKind.ChooseCard => optionCount > 0,
            NativeChoiceSurfaceKind.HandUpgrade => optionCount > 1,
            _ => optionCount > 0 && (requireManualConfirmation || optionCount > requestedMinSelect),
        };

    public static bool HasChooseCardOpenGateElapsed(
        ulong openedAtTicks,
        ulong nowTicks,
        ulong minimumOpenMilliseconds = ChooseCardMinimumOpenMilliseconds)
        => openedAtTicks > 0
           && nowTicks >= openedAtTicks
           && nowTicks - openedAtTicks > minimumOpenMilliseconds;

    public static bool ShouldWaitAfterHandDeselect(int deselectedCount)
        => deselectedCount > 0;

    public static long ComputeHolderWaitDeadline(
        long commitDeadline,
        long nowTick,
        long retryWindowMilliseconds = HandCardHolderRetryMilliseconds)
    {
        if (commitDeadline <= nowTick)
            return commitDeadline;
        long clampedRetry = Math.Max(0L, retryWindowMilliseconds);
        long retryDeadline = nowTick > long.MaxValue - clampedRetry
            ? long.MaxValue
            : nowTick + clampedRetry;
        return Math.Min(commitDeadline, retryDeadline);
    }
}

/// <summary>
/// Defers snapshotting mutable combat-pile choice options when
/// <c>SignalPlayerChoiceBegun</c> suspends across turn-setup hooks (e.g. Tyranny + Furnace),
/// emitting synchronously as soon as the choice resumes before the caller reads the pile.
/// </summary>
internal sealed class DeferredChoiceObservationGate<TRequest>(
    Func<TRequest?> emit,
    Action<TRequest, Task> attachCompletion)
    where TRequest : class
{
    private bool _emitted;
    private Task? _deferredBegunTask;
    private Task? _choiceCompletionTask;
    private TRequest? _emittedRequest;

    public bool IsDeferred => _deferredBegunTask != null;
    public bool HasEmitted => _emitted;
    public TRequest? EmittedRequest => _emittedRequest;

    public bool AttachSignalBegun(Task begunTask)
    {
        if (_emitted || _deferredBegunTask != null || begunTask.IsCompleted)
            return false;
        _deferredBegunTask = begunTask;
        _ = begunTask.ContinueWith(
            static (completed, state) =>
            {
                if (completed.Status != TaskStatus.RanToCompletion)
                    return;
                ((DeferredChoiceObservationGate<TRequest>)state!).EmitNow();
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    public TRequest? CompleteInvocation(Task choiceCompletionTask)
    {
        _choiceCompletionTask = choiceCompletionTask;
        if (_emittedRequest is { } alreadyEmitted)
        {
            attachCompletion(alreadyEmitted, choiceCompletionTask);
            return alreadyEmitted;
        }
        if (_deferredBegunTask != null)
            return null;
        return EmitNow();
    }

    public TRequest? EmitNow()
    {
        if (_emitted)
            return _emittedRequest;
        _emitted = true;
        TRequest? request = emit();
        _emittedRequest = request;
        if (request != null && _choiceCompletionTask != null)
            attachCompletion(request, _choiceCompletionTask);
        return request;
    }
}
