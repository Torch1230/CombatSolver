namespace CombatSolver;

internal enum NativeChoiceSurfaceKind
{
    ChooseCard,
    SimpleGrid,
    CombatPile,
    Hand,
    HandUpgrade,
}

internal static class NativeChoiceGuards
{
    public const ulong ChooseCardMinimumOpenMilliseconds = 350;
    public const long HandCardHolderRetryMilliseconds = 2_000;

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
