using System.Reflection;
using System.Threading.Channels;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using STS2RitsuLib.Patching.Models;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;

namespace CombatSolver;

internal readonly record struct NativeChoiceObservedOption(
    string CardId,
    int UpgradeLevel,
    string StateKey);

internal sealed record NativeChoiceRequest(
    long Sequence,
    NativeChoiceSurfaceKind Surface,
    Player Player,
    IReadOnlyList<CardModel> Options,
    IReadOnlyList<NativeChoiceObservedOption>? ObservedOptions,
    int MinSelect,
    int MaxSelect,
    bool RequiresSurface,
    bool CanSkip,
    bool RequireManualConfirmation,
    string SourceId,
    PileType SourcePile = PileType.None)
{
    public IReadOnlyList<CardModel> Options { get; set; } = Options;
    public IReadOnlyList<NativeChoiceObservedOption>? ObservedOptions { get; set; } = ObservedOptions;
    public int MinSelect { get; set; } = MinSelect;
    public int MaxSelect { get; set; } = MaxSelect;
    public bool RequiresSurface { get; set; } = RequiresSurface;
    public int RequestedMinSelect { get; init; } = MinSelect;
    public int RequestedMaxSelect { get; init; } = MaxSelect;
    public Func<IReadOnlyList<CardModel>>? LiveOptionsProvider { get; init; }
    public uint? RecordedChoiceId { get; init; }
    public Task? Completion { get; set; }
    public bool IsPending => Completion?.IsCompleted != true;

    public bool RefreshLiveOptions()
    {
        if (LiveOptionsProvider == null)
            return false;
        CardModel[] refreshed = LiveOptionsProvider().ToArray();
        int optionCount = refreshed.Length;
        bool requiresSurface = NativeChoiceGuards.ComputeRequiresSurface(
            Surface,
            optionCount,
            RequestedMinSelect,
            RequireManualConfirmation);
        Options = refreshed;
        MinSelect = Math.Min(RequestedMinSelect, optionCount);
        MaxSelect = Math.Min(RequestedMaxSelect, optionCount);
        RequiresSurface = requiresSurface;
        ObservedOptions = requiresSurface
            ? null
            : refreshed
                .Select(option => new NativeChoiceObservedOption(
                    option.Id.Entry,
                    option.CurrentUpgradeLevel,
                    HotImportSupport.FormatLiveChoiceCardKey(option)))
                .ToArray();
        if (RecordedChoiceId is { } choiceId)
        {
            CombatReplayRecording.UpdatePendingChoiceCandidates(
                choiceId,
                Surface,
                Player,
                refreshed,
                MinSelect,
                MaxSelect,
                SourceId);
        }
        return true;
    }
}

internal sealed record NativeChoiceTrace(
    long Order,
    long Sequence,
    string Owner,
    NativeChoiceSurfaceKind Surface,
    string Stage,
    int Turn,
    long OccurredAtMilliseconds);

internal class NativeChoicePlanMismatchException(string message)
    : InvalidOperationException(message);

internal class NativeChoiceSurfaceMismatchException(string message)
    : InvalidOperationException(message);

internal sealed class NativeChoiceSurfaceTimeoutException(string message)
    : NativeChoiceSurfaceMismatchException(message);

internal sealed class NativeChoicePlanNotRequestedException(string message)
    : NativeChoicePlanMismatchException(message);

internal static class NativeChoiceRuntime
{
    private static readonly MethodInfo CancelHandSelectionMethod = AccessTools.Method(
        typeof(NPlayerHand),
        "CancelHandSelectionIfNecessary")
        ?? throw new MissingMethodException(typeof(NPlayerHand).FullName, "CancelHandSelectionIfNecessary");
    private static readonly List<NativeChoiceSession> Sessions = [];
    private static readonly List<NativeChoiceTrace> Traces = [];
    private static readonly object TraceSync = new();
    [ThreadStatic]
    private static Stack<DeferredChoiceObservationGate<NativeChoiceRequest>>? t_deferredObservations;
    private static long _nextSequence;
    private static long _nextTraceOrder;
    private static int _sceneExitCancellationCountForTesting;

    internal static int SceneExitCancellationCountForTesting
        => _sceneExitCancellationCountForTesting;

    internal static IReadOnlyList<NativeChoiceTrace> TraceSnapshotForTesting
    {
        get
        {
            lock (TraceSync)
                return Traces.ToArray();
        }
    }

    internal static void ResetTraceForTesting()
    {
        lock (TraceSync)
        {
            Traces.Clear();
            _nextTraceOrder = 0;
            _sceneExitCancellationCountForTesting = 0;
        }
    }

    public static NativeChoiceSession Begin(
        CombatState combat,
        Player player,
        string owner)
    {
        NativeChoiceSession session = new(combat, player, owner);
        Sessions.Add(session);
        return session;
    }

    public static DeferredChoiceObservationGate<NativeChoiceRequest> BeginDeferredObservation(
        NativeChoiceSurfaceKind surface,
        Player player,
        Func<IReadOnlyList<CardModel>> liveOptionsProvider,
        int minSelect,
        int maxSelect,
        bool canSkip = false,
        bool requireManualConfirmation = false,
        string sourceId = "",
        PileType sourcePile = PileType.None)
    {
        uint? reservedChoiceId = CombatReplayRecording.PeekNextChoiceId(player);
        DeferredChoiceObservationGate<NativeChoiceRequest> gate = new(
            emit: () =>
            {
                IReadOnlyList<CardModel> options = liveOptionsProvider();
                bool requiresSurface = NativeChoiceGuards.ComputeRequiresSurface(
                    surface,
                    options.Count,
                    minSelect,
                    requireManualConfirmation);
                return Observe(
                    surface,
                    player,
                    options,
                    minSelect,
                    maxSelect,
                    requiresSurface,
                    canSkip: canSkip,
                    requireManualConfirmation: requireManualConfirmation,
                    sourceId: sourceId,
                    sourcePile: sourcePile,
                    liveOptionsProvider: liveOptionsProvider,
                    explicitChoiceId: reservedChoiceId);
            },
            attachCompletion: static (request, completion) => request.Completion = completion);
        (t_deferredObservations ??= new Stack<DeferredChoiceObservationGate<NativeChoiceRequest>>()).Push(gate);
        return gate;
    }

    internal static void TryAttachDeferredSignalBegun(Task begunTask)
    {
        if (t_deferredObservations is { Count: > 0 } stack)
            stack.Peek().AttachSignalBegun(begunTask);
    }

    internal static void EndDeferredObservation(
        DeferredChoiceObservationGate<NativeChoiceRequest>? gate,
        Task choiceTask)
    {
        if (gate == null)
            return;
        if (t_deferredObservations is { Count: > 0 } stack)
        {
            if (ReferenceEquals(stack.Peek(), gate))
            {
                stack.Pop();
            }
            else
            {
                // Keep stack balanced even if a nested call exited unexpectedly.
                Stack<DeferredChoiceObservationGate<NativeChoiceRequest>> retained = new();
                while (stack.Count > 0)
                {
                    DeferredChoiceObservationGate<NativeChoiceRequest> top = stack.Pop();
                    if (ReferenceEquals(top, gate))
                        break;
                    retained.Push(top);
                }
                while (retained.Count > 0)
                    stack.Push(retained.Pop());
            }
        }
        gate.CompleteInvocation(choiceTask);
    }

    public static NativeChoiceRequest? Observe(
        NativeChoiceSurfaceKind surface,
        Player player,
        IReadOnlyList<CardModel> options,
        int minSelect,
        int maxSelect,
        bool requiresSurface,
        bool canSkip = false,
        bool requireManualConfirmation = false,
        string sourceId = "",
        PileType sourcePile = PileType.None,
        Func<IReadOnlyList<CardModel>>? liveOptionsProvider = null,
        uint? explicitChoiceId = null)
    {
        CombatReplayRecording.ObserveChoiceCandidates(
            surface, player, options, minSelect, maxSelect, sourceId, explicitChoiceId);
        if (MegaCrit.Sts2.Core.Runs.RunManager.Instance.CardSelectorStack.GetSelector(player) != null || Sessions.Count == 0)
            return null;
        NativeChoiceSession session = Sessions[^1];
        if (!ReferenceEquals(session.Player, player)
            || !ReferenceEquals(session.Combat, CombatManager.Instance.DebugOnlyGetState()))
        {
            return null;
        }

        CardModel[] observedOptions = options.ToArray();
        NativeChoiceObservedOption[]? observedIdentities = requiresSurface
            ? null
            : observedOptions
                .Select(option => new NativeChoiceObservedOption(
                    option.Id.Entry,
                    option.CurrentUpgradeLevel,
                    HotImportSupport.FormatLiveChoiceCardKey(option)))
                .ToArray();
        int optionCount = observedOptions.Length;
        NativeChoiceRequest request = new(
            Interlocked.Increment(ref _nextSequence),
            surface,
            player,
            observedOptions,
            observedIdentities,
            Math.Min(minSelect, optionCount),
            Math.Min(maxSelect, optionCount),
            requiresSurface,
            canSkip,
            requireManualConfirmation,
            sourceId,
            sourcePile)
        {
            RequestedMinSelect = minSelect,
            RequestedMaxSelect = maxSelect,
            LiveOptionsProvider = liveOptionsProvider,
            RecordedChoiceId = explicitChoiceId,
        };
        session.Enqueue(request);
        return request;
    }

    internal static void End(NativeChoiceSession session)
    {
        int index = Sessions.FindLastIndex(candidate => ReferenceEquals(candidate, session));
        if (index < 0)
            throw new InvalidOperationException($"原生选牌会话 {session.Owner} 没有注册为活动会话。");
        Sessions.RemoveAt(index);
    }

    internal static bool CancelActiveHandSelectionForSceneExit()
    {
        if (Sessions.Count == 0
            || NPlayerHand.Instance is not { IsInCardSelection: true } hand
            || !hand.IsInsideTree())
        {
            return false;
        }

        Sessions[^1].ReleaseVisibleSurface();
        CancelHandSelectionMethod.Invoke(hand, null);
        _sceneExitCancellationCountForTesting++;
        Entry.Logger.Info(
            "[CombatSolver/Test] NATIVE_CHOICE_CANCELED reason=scene_exit surface=Hand");
        return true;
    }

    internal static void CancelActiveHandSelection()
    {
        if (NPlayerHand.Instance is { IsInCardSelection: true } hand)
            CancelHandSelectionMethod.Invoke(hand, null);
    }

    internal static void RecordTrace(
        NativeChoiceSession session,
        NativeChoiceRequest request,
        string stage)
    {
        int turn = session.Player.PlayerCombatState?.TurnNumber ?? -1;
        lock (TraceSync)
        {
            Traces.Add(new NativeChoiceTrace(
                ++_nextTraceOrder,
                request.Sequence,
                session.Owner,
                request.Surface,
                stage,
                turn,
                System.Environment.TickCount64));
        }
    }
}

internal sealed class NativeChoiceSession : IDisposable
{
    private readonly Channel<NativeChoiceRequest> _requests = Channel.CreateUnbounded<NativeChoiceRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource<NativeChoiceRequest> _firstVisibleRequest = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _allPlansConsumed = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _pausedAtPlan = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<long> _visibleTraceSequences = [];
    private int _pauseBeforePlanIndex = -1;
    private bool _detachOnLastSelection;
    private NativeChoiceSurfaceLock? _surfaceLock;
    private CancellationTokenSource? _driverCancellation;
    private IReadOnlyList<PlanCardChoice>? _plans;
    private Task? _driver;
    private bool _producerCompleted;
    private bool _detached;
    private bool _disposed;

    public NativeChoiceSession(CombatState combat, Player player, string owner)
    {
        Combat = combat;
        Player = player;
        Owner = owner;
    }

    public CombatState Combat { get; }
    public Player Player { get; }
    public string Owner { get; }
    public Task<int> PausedAtPlanTask => _pausedAtPlan.Task;
    public Task? DriverTask => _driver;
    public bool PausedAtPlan => _pausedAtPlan.Task.IsCompletedSuccessfully;
    public NativeChoiceRequest? PausedRequest { get; private set; }
    public bool HasVisibleRequest => _firstVisibleRequest.Task.IsCompletedSuccessfully;
    public long FirstVisibleSequence => HasVisibleRequest ? _firstVisibleRequest.Task.Result.Sequence : 0;
    public long LatestVisibleSequence { get; private set; }
    public bool IsVisibleSurfaceOpen
        => _firstVisibleRequest.Task.IsCompletedSuccessfully
           && NativeChoiceSurface.IsVisible(_firstVisibleRequest.Task.Result.Surface);
    public bool IsVisibleChoicePending
    {
        get
        {
            if (!_firstVisibleRequest.Task.IsCompletedSuccessfully || !_firstVisibleRequest.Task.Result.IsPending)
                return false;
            return NativeChoiceSurface.IsPresent(_firstVisibleRequest.Task.Result.Surface);
        }
    }

    public void Enqueue(NativeChoiceRequest request)
    {
        if (_producerCompleted)
            throw new InvalidOperationException($"原生选牌会话 {Owner} 完成后又收到选择请求。");
        if (!_requests.Writer.TryWrite(request))
            throw new InvalidOperationException($"原生选牌会话 {Owner} 无法记录选择请求。");
        if (request.RequiresSurface)
        {
            LatestVisibleSequence = request.Sequence;
            _firstVisibleRequest.TrySetResult(request);
        }
        NativeChoiceRuntime.RecordTrace(this, request, "Requested");
        Entry.Logger.Info(
            $"[CombatSolver/Test] NATIVE_CHOICE_REQUEST owner={Owner} sequence={request.Sequence} " +
            $"surface={request.Surface} visible={request.RequiresSurface} source={request.SourceId} " +
            $"options={request.Options.Count} select={request.MinSelect}..{request.MaxSelect} " +
            $"manual_confirmation={request.RequireManualConfirmation} " +
            $"card_selection_rng={request.Player.RunState.Rng.CombatCardSelection._counter}");
    }

    public async Task<bool> WaitForFirstVisibleSurfaceAsync(
        NGame host,
        Task phaseTask,
        CancellationToken token)
    {
        Task winner = await Task.WhenAny(_firstVisibleRequest.Task, phaseTask).WaitAsync(token);
        if (ReferenceEquals(winner, phaseTask))
        {
            await phaseTask;
            return false;
        }

        NativeChoiceRequest request = await _firstVisibleRequest.Task.WaitAsync(token);
        NativeChoiceWaitBudget waitBudget = new(System.Environment.TickCount64, NativeChoiceWaitBudget.DefaultTimeoutMilliseconds);
        NativeChoiceSurfaceState previousState = NativeChoiceSurfaceState.Missing;
        NativeChoiceOcclusionReason previousReason = NativeChoiceOcclusionReason.None;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (phaseTask.IsCompleted || !request.IsPending) return false;
            NativeChoiceSurfaceAssessment assessment = NativeChoiceSurface.Assess(request.Surface, out _);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible)
                break;
            if (assessment.State != previousState || assessment.OcclusionReason != previousReason)
            {
                Entry.Logger.Info(
                    $"[CombatSolver/Test] NATIVE_CHOICE_SURFACE owner={Owner} sequence={request.Sequence} " +
                    $"surface={request.Surface} phase=wait state={assessment.State} reason={assessment.OcclusionReason}");
                previousState = assessment.State;
                previousReason = assessment.OcclusionReason;
            }
            if (waitBudget.AdvanceAndIsExpired(assessment.State, System.Environment.TickCount64, chargeWhenVisible: false))
                throw new NativeChoiceSurfaceTimeoutException($"30 秒内没有出现原生选牌页面 {request.Surface}（来源 {request.SourceId}）。");
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        if (phaseTask.IsCompleted || !IsVisibleChoicePending) return false;
        request.RefreshLiveOptions();
        RecordVisibleOnce(request);
        Entry.Logger.Info(
            $"[CombatSolver/Test] NATIVE_CHOICE_VISIBLE owner={Owner} sequence={request.Sequence} " +
            $"surface={request.Surface}");
        return true;
    }

    public void RecordSearchStarted()
    {
        NativeChoiceRequest request = _firstVisibleRequest.Task.IsCompletedSuccessfully
            ? _firstVisibleRequest.Task.Result
            : throw new InvalidOperationException($"原生选牌会话 {Owner} 尚未显示页面。");
        NativeChoiceRuntime.RecordTrace(this, request, "SearchStarted");
    }

    public void RecordPlanReady()
    {
        NativeChoiceRequest request = _firstVisibleRequest.Task.IsCompletedSuccessfully
            ? _firstVisibleRequest.Task.Result
            : throw new InvalidOperationException($"原生选牌会话 {Owner} 尚未显示页面。");
        NativeChoiceRuntime.RecordTrace(this, request, "PlanReady");
    }

    public void SetPlanAndStartDriving(
        NGame host,
        IReadOnlyList<PlanCardChoice> plans,
        CancellationToken token,
        bool detachOnLastSelection = false,
        int pauseBeforePlanIndex = -1)
    {
        if (_plans != null)
            throw new InvalidOperationException($"原生选牌会话 {Owner} 已经安装计划。");
        _plans = plans;
        _detachOnLastSelection = detachOnLastSelection;
        _pauseBeforePlanIndex = pauseBeforePlanIndex;
        if (plans.Count == 0)
            _allPlansConsumed.TrySetResult();
        _driverCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _driver = DriveAsync(host, _driverCancellation.Token);
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            _driver = UnattendedAsyncActivityTracker.Track(_driver);
    }

    public async Task WaitForAllPlansConsumedAsync(CancellationToken token)
    {
        Task driver = _driver
            ?? throw new InvalidOperationException($"原生选牌会话 {Owner} 尚未启动驱动器。");
        Task winner = await Task.WhenAny(_allPlansConsumed.Task, driver).WaitAsync(token);
        if (ReferenceEquals(winner, driver))
        {
            await driver;
            throw new InvalidOperationException($"原生选牌会话 {Owner} 在消费全部计划前结束。");
        }
        await _allPlansConsumed.Task.WaitAsync(token);
    }

    /// <summary>
    /// 等待全部计划消费完成，或者在指定计划处交还选牌界面。返回 <c>true</c> 表示已经暂停。
    /// </summary>
    public async Task<bool> WaitForAllPlansConsumedOrPauseAsync(CancellationToken token)
    {
        Task driver = _driver
            ?? throw new InvalidOperationException($"原生选牌会话 {Owner} 尚未启动驱动器。");
        Task winner = await Task.WhenAny(_allPlansConsumed.Task, _pausedAtPlan.Task, driver)
            .WaitAsync(token);
        if (PausedAtPlan)
            return true;
        if (ReferenceEquals(winner, driver) && !_allPlansConsumed.Task.IsCompleted)
        {
            await driver;
            throw new InvalidOperationException($"原生选牌会话 {Owner} 在消费全部计划前结束。");
        }
        await _allPlansConsumed.Task.WaitAsync(token);
        return false;
    }

    public async Task AwaitProducerAndCompleteAsync(Task producerTask)
    {
        Task driver = _driver
            ?? throw new InvalidOperationException($"原生选牌会话 {Owner} 尚未启动驱动器。");
        Task winner = await Task.WhenAny(producerTask, driver);
        if (ReferenceEquals(winner, driver) && !producerTask.IsCompleted)
            await driver;
        await producerTask;
        await CompleteAsync();
    }

    public async Task AwaitPhaseAsync(Task phaseTask)
    {
        if (_driver == null)
        {
            await phaseTask;
            return;
        }
        Task winner = await Task.WhenAny(phaseTask, _driver);
        if (ReferenceEquals(winner, _driver) && !phaseTask.IsCompleted)
            await _driver;
        await phaseTask;
    }

    public async Task CompleteAsync()
    {
        if (_producerCompleted)
            throw new InvalidOperationException($"原生选牌会话 {Owner} 被重复完成。");
        _producerCompleted = true;
        _requests.Writer.Complete();
        if (_driver != null)
            await _driver;
    }

    public async Task CompleteAndDetachAsync()
    {
        if (_producerCompleted)
            throw new InvalidOperationException($"原生选牌会话 {Owner} 被重复完成。");
        _producerCompleted = true;
        _requests.Writer.Complete();
        Detach();
        if (_driver != null)
            await _driver;
    }

    public void ReleaseVisibleSurface()
    {
        _surfaceLock?.Dispose();
        _surfaceLock = null;
    }

    internal async Task SelectVisibleCardsForTesting(
        NGame host,
        IReadOnlyList<CardModel> selected,
        CancellationToken token)
    {
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("只有无人值守测试可以模拟玩家完成原生选牌。");

        NativeChoiceRequest request = await _firstVisibleRequest.Task.WaitAsync(token);
        NativeChoiceSurfaceLock surfaceLock = await NativeChoiceSurface.WaitAndLockAsync(
            host,
            request,
            token);
        using (surfaceLock)
            await NativeChoiceSurface.SelectAsync(host, surfaceLock, request, selected, token);
        NativeChoiceRuntime.RecordTrace(this, request, "ManualSelected");
    }

    internal async Task SelectPlannedOrDifferentVisibleCardsForTesting(
        NGame host,
        PlanCardChoice plan,
        bool different,
        CancellationToken token)
    {
        if (!UnattendedTestRunner.IsActive)
            throw new InvalidOperationException("只有无人值守测试可以模拟原生选牌。");
        NativeChoiceRequest request = await _firstVisibleRequest.Task.WaitAsync(token);
        using NativeChoiceSurfaceLock surfaceLock = await NativeChoiceSurface.WaitAndLockAsync(
            host, request, token);
        request.RefreshLiveOptions();
        IReadOnlyList<CardModel> planned = ResolvePlannedCards(plan, request, useObservedIdentity: false);
        IReadOnlyList<CardModel> selected = planned;
        if (different)
        {
            if (planned.Count == 0)
                throw new InvalidOperationException("选牌失配夹具需要计划删牌。");
            CardModel alternative = request.Options.FirstOrDefault(option => !planned.Contains(option))
                ?? throw new InvalidOperationException("选牌失配夹具没有可选的另一张牌。");
            selected = [alternative, .. planned.Skip(1)];
        }
        await NativeChoiceSurface.SelectAsync(host, surfaceLock, request, selected, token);
        NativeChoiceRuntime.RecordTrace(this, request, "ManualSelected");
    }

    internal async Task InteractWithFirstChoiceForTesting(NGame host, bool confirm, CancellationToken token)
    {
        if (!UnattendedTestRunner.IsActive) throw new InvalidOperationException("Only unattended tests may inject choice input.");
        NativeChoiceRequest request = await _firstVisibleRequest.Task.WaitAsync(token);
        request.RefreshLiveOptions();
        if (confirm)
        {
            int count = request.Surface == NativeChoiceSurfaceKind.ChooseCard && !request.CanSkip
                ? 1 : request.MinSelect;
            await SelectVisibleCardsForTesting(host, request.Options.Take(count).ToArray(), token);
        }
        else
        {
            if (request.Surface != NativeChoiceSurfaceKind.Hand || !request.RequireManualConfirmation)
                throw new InvalidOperationException("Partial-selection fixture requires a hand confirmation page.");
            NCardHolder holder = NPlayerHand.Instance!.GetCardHolder(request.Options[0])
                ?? throw new InvalidOperationException("Partial-selection fixture card holder is missing.");
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
            NativeChoiceRuntime.RecordTrace(this, request, "ManualHighlighted");
        }
    }

    private async Task DriveAsync(NGame host, CancellationToken token)
    {
        IReadOnlyList<PlanCardChoice> plans = _plans
            ?? throw new InvalidOperationException($"原生选牌会话 {Owner} 缺少计划。");
        int planIndex = 0;
        await foreach (NativeChoiceRequest request in _requests.Reader.ReadAllAsync(token))
        {
            if (request.Options.Count == 0
                && request.MinSelect == 0
                && request.MaxSelect == 0)
            {
                bool consumedEmptyPlan = planIndex < plans.Count
                    && plans[planIndex].Cards.Count == 0
                    && IsEmptyNoOpPlanCompatible(request, plans[planIndex]);
                if (consumedEmptyPlan)
                {
                    planIndex++;
                    if (planIndex == plans.Count)
                    {
                        if (_detachOnLastSelection) Detach();
                        _allPlansConsumed.TrySetResult();
                    }
                }
                Entry.Logger.Info(
                    $"[CombatSolver/Test] NATIVE_CHOICE_NO_OP owner={Owner} sequence={request.Sequence} " +
                    $"surface={request.Surface} source={request.SourceId} " +
                    $"consumed_empty_plan={consumedEmptyPlan}");
                NativeChoiceRuntime.RecordTrace(this, request, "NoOp");
                continue;
            }

            if (!request.RequiresSurface)
            {
                // An implicit all-card selection (options.Count > 0, !RequireManualConfirmation,
                // options.Count <= MinSelect) may or may not have a corresponding PlanCardChoice.
                // Consume plans[planIndex] only when it matches this implicit window cleanly;
                // otherwise leave planIndex untouched for subsequent choices (and any genuinely
                // unrequested non-empty plan still fails at session end).
                if (planIndex < plans.Count
                    && TryMatchImplicitPlan(plans[planIndex], request, out IReadOnlyList<CardModel> implicitSelected))
                {
                    PlanCardChoice implicitPlan = plans[planIndex];
                    if (_detachOnLastSelection && planIndex + 1 == plans.Count) Detach();
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] NATIVE_CHOICE_IMPLICIT owner={Owner} sequence={request.Sequence} " +
                        $"source={implicitPlan.SourceId} cards={string.Join(',', implicitPlan.Cards.Select(card => card.CardId))}");
                    Entry.Logger.Info(
                        $"[CombatSolver/Test] NATIVE_CHOICE_SELECTED owner={Owner} sequence={request.Sequence} " +
                        $"surface={request.Surface} source={implicitPlan.SourceId} context={implicitPlan.ContextId} " +
                        $"planned={string.Join(',', implicitPlan.Cards.Select(card =>
                            $"{card.CardId}+{card.UpgradeLevel}#src{card.SourceOccurrence}/opt{card.OptionOccurrence}"))} " +
                        $"selected={string.Join(',', implicitSelected.Select(static option => HotImportSupport.FormatLiveChoiceCardKey(option)))}");
                    NativeChoiceRuntime.RecordTrace(this, request, "Selected");
                    planIndex++;
                    if (planIndex == plans.Count)
                        _allPlansConsumed.TrySetResult();
                    continue;
                }

                Entry.Logger.Info(
                    $"[CombatSolver/Test] NATIVE_CHOICE_IMPLICIT_AUTO owner={Owner} sequence={request.Sequence} " +
                    $"surface={request.Surface} source={request.SourceId} options={request.Options.Count}");
                NativeChoiceRuntime.RecordTrace(this, request, "ImplicitAuto");
                continue;
            }

            if (planIndex >= plans.Count)
            {
                throw new NativeChoicePlanNotRequestedException(
                    $"原生选牌会话 {Owner} 收到计划外选择：{request.SourceId}/{request.Surface}。");
            }

            if (planIndex == _pauseBeforePlanIndex && request.RequiresSurface)
            {
                PausedRequest = request;
                _pausedAtPlan.TrySetResult(planIndex);
                Entry.Logger.Info(
                    $"[CombatSolver/Test] NATIVE_CHOICE_PAUSED owner={Owner} sequence={request.Sequence} " +
                    $"surface={request.Surface} source={request.SourceId} plan_index={planIndex}");
                NativeChoiceRuntime.RecordTrace(this, request, "PausedForRetainCard");
                return;
            }

            PlanCardChoice plan = plans[planIndex];
            IReadOnlyList<CardModel> selected;
            using (NativeChoiceSurfaceLock surfaceLock = await NativeChoiceSurface.WaitAndLockAsync(host, request, token))
            {
                _surfaceLock = surfaceLock;
                RecordVisibleOnce(request);
                // A visible page can remain open while the search runs. Match only after the page
                // is locked, against its current semantic identity, so stale plans fail safely.
                try
                {
                    request.RefreshLiveOptions();
                    selected = ResolvePlannedCards(plan, request, useObservedIdentity: false);
                    // Confirming the final phase choice can synchronously enter the next player's setup.
                    if (_detachOnLastSelection && planIndex + 1 == plans.Count) Detach();
                    await NativeChoiceSurface.SelectAsync(host, surfaceLock, request, selected, token);
                }
                finally
                {
                    if (ReferenceEquals(_surfaceLock, surfaceLock)) _surfaceLock = null;
                }
            }
            Entry.Logger.Info(
                $"[CombatSolver/Test] NATIVE_CHOICE_SELECTED owner={Owner} sequence={request.Sequence} " +
                $"surface={request.Surface} source={plan.SourceId} context={plan.ContextId} " +
                $"planned={string.Join(',', plan.Cards.Select(card =>
                    $"{card.CardId}+{card.UpgradeLevel}#src{card.SourceOccurrence}/opt{card.OptionOccurrence}"))} " +
                $"selected={string.Join(',', selected.Select(static option => HotImportSupport.FormatLiveChoiceCardKey(option)))}");
            NativeChoiceRuntime.RecordTrace(this, request, "Selected");
            planIndex++;
            if (planIndex == plans.Count)
                _allPlansConsumed.TrySetResult();
        }

        while (planIndex < plans.Count && plans[planIndex].Cards.Count == 0)
            planIndex++;
        if (planIndex != plans.Count)
        {
            PlanCardChoice next = plans[planIndex];
            throw new NativeChoicePlanNotRequestedException(
                $"原生选牌会话 {Owner} 仍有 {plans.Count - planIndex} 个计划没有被游戏请求；" +
                $"下一个={next.SourceId}/{next.Effect}/{next.ContextId}。");
        }
    }

    private static IReadOnlyList<CardModel> ResolvePlannedCards(
        PlanCardChoice plan,
        NativeChoiceRequest request,
        bool useObservedIdentity)
    {
        if (useObservedIdentity && request.ObservedOptions == null)
            throw new InvalidOperationException("隐式原生选牌请求缺少冻结候选身份。");
        if (useObservedIdentity && request.ObservedOptions!.Count != request.Options.Count)
            throw new InvalidOperationException("隐式原生选牌请求的冻结候选数量与候选列表不一致。");

        List<CardModel> selected = [];
        foreach (PlanCardToken token in plan.Cards)
        {
            CardModel? card = SelectPlannedCard(token, request, useObservedIdentity, selected);
            if (card == null)
            {
                throw new NativeChoicePlanMismatchException(
                    $"原生选牌页面找不到 {token.CardId}+{token.UpgradeLevel}#{token.OptionOccurrence}；" +
                    $"观测候选={(request.ObservedOptions == null ? "-" : string.Join(',', request.ObservedOptions.Select(option => option.StateKey)))}；" +
                    $"当前候选={string.Join(',', request.Options.Select(static option => HotImportSupport.FormatLiveChoiceCardKey(option)))}。");
            }
            if (selected.Contains(card))
                throw new InvalidOperationException($"原生选牌计划重复选择了 {token.CardId}。");
            selected.Add(card);
        }

        int effectiveMinSelect = request.RequiresSurface
            ? request.MinSelect
            : Math.Min(request.MinSelect, request.Options.Count);
        if (selected.Count < effectiveMinSelect || selected.Count > request.MaxSelect)
        {
            throw new NativeChoicePlanMismatchException(
                $"原生选牌页面要求选择 {effectiveMinSelect}..{request.MaxSelect} 张，" +
                $"当前计划选择 {selected.Count} 张。");
        }
        return selected;
    }

    private void RecordVisibleOnce(NativeChoiceRequest request)
    {
        if (_visibleTraceSequences.Add(request.Sequence))
            NativeChoiceRuntime.RecordTrace(this, request, "Visible");
    }

    private static bool TryMatchImplicitPlan(
        PlanCardChoice plan,
        NativeChoiceRequest request,
        out IReadOnlyList<CardModel> selected)
    {
        selected = [];
        if (plan.ContextId == HotPlanMaterializer.RequiresSurfaceContextId
            || !IsImplicitPlanSourceCompatible(request, plan)
            || !IsImplicitPlanPileCompatible(request, plan))
        {
            return false;
        }
        if (request.ObservedOptions == null)
            throw new InvalidOperationException("隐式原生选牌请求缺少冻结候选身份。");
        if (!TryResolveObservedPlannedCards(plan, request, out List<CardModel> resolved))
            return false;
        if (!IsValidImplicitSelection(request, plan, resolved))
            return false;
        selected = resolved;
        return true;
    }

    private static bool IsEmptyNoOpPlanCompatible(NativeChoiceRequest request, PlanCardChoice plan)
    {
        if (!IsImplicitPlanSourceCompatible(request, plan))
            return false;
        if (plan.SourcePile == PileType.None && string.IsNullOrEmpty(plan.SourceId))
            return true;
        return IsImplicitPlanPileCompatible(request, plan);
    }

    private static bool IsImplicitPlanSourceCompatible(NativeChoiceRequest request, PlanCardChoice plan)
        => string.IsNullOrEmpty(request.SourceId)
            || string.IsNullOrEmpty(plan.SourceId)
            || string.Equals(request.SourceId, plan.SourceId, StringComparison.Ordinal);

    private static bool IsImplicitPlanPileCompatible(NativeChoiceRequest request, PlanCardChoice plan)
    {
        if (request.SourcePile != PileType.None)
            return plan.SourcePile == request.SourcePile;

        return request.Surface switch
        {
            NativeChoiceSurfaceKind.Hand or NativeChoiceSurfaceKind.HandUpgrade => plan.SourcePile == PileType.Hand,
            NativeChoiceSurfaceKind.CombatPile => plan.SourcePile is PileType.Draw or PileType.Discard or PileType.Exhaust,
            NativeChoiceSurfaceKind.SimpleGrid => plan.SourcePile is PileType.None or PileType.Deck,
            NativeChoiceSurfaceKind.ChooseCard => plan.SourcePile == PileType.None,
            _ => false,
        };
    }

    private static bool TryResolveObservedPlannedCards(
        PlanCardChoice plan,
        NativeChoiceRequest request,
        out List<CardModel> selected)
    {
        selected = [];
        int effectiveMinSelect = Math.Min(request.MinSelect, request.Options.Count);
        if (plan.Cards.Count < effectiveMinSelect || plan.Cards.Count > request.MaxSelect)
            return false;

        IReadOnlyList<NativeChoiceObservedOption> observed = request.ObservedOptions!;
        if (observed.Count != request.Options.Count)
            throw new InvalidOperationException("隐式原生选牌请求的冻结候选数量与候选列表不一致。");

        List<CardModel> resolved = new(plan.Cards.Count);
        foreach (PlanCardToken token in plan.Cards)
        {
            CardModel? card = SelectPlannedCard(token, request, useObservedIdentity: true, resolved);
            if (card == null || resolved.Contains(card))
                return false;
            resolved.Add(card);
        }

        selected = resolved;
        return true;
    }

    private static CardModel? SelectPlannedCard(
        PlanCardToken token,
        NativeChoiceRequest request,
        bool useObservedIdentity,
        List<CardModel> alreadySelected)
    {
        IReadOnlyList<CardModel> options = request.Options;
        IReadOnlyList<NativeChoiceObservedOption>? observed = useObservedIdentity
            ? request.ObservedOptions!
            : null;

        List<int>? matchingIndices = null;
        int firstMatchIndex = -1;
        for (int i = 0; i < options.Count; i++)
        {
            bool matches = observed != null
                ? observed[i].CardId == token.CardId && observed[i].UpgradeLevel == token.UpgradeLevel
                : options[i].Id.Entry == token.CardId && options[i].CurrentUpgradeLevel == token.UpgradeLevel;
            if (!matches)
                continue;

            if (firstMatchIndex < 0)
            {
                firstMatchIndex = i;
            }
            else
            {
                matchingIndices ??= [firstMatchIndex];
                matchingIndices.Add(i);
            }
        }

        if (firstMatchIndex < 0)
            return null;

        int rawOccurrence = Math.Max(0, token.OptionOccurrence);
        if (matchingIndices == null)
            return rawOccurrence == 0 ? options[firstMatchIndex] : null;

        if (!string.IsNullOrEmpty(token.StateKey))
        {
            if (rawOccurrence < matchingIndices.Count)
            {
                int rawOptionIndex = matchingIndices[rawOccurrence];
                CardModel rawCandidate = options[rawOptionIndex];
                if (!alreadySelected.Contains(rawCandidate))
                {
                    string rawStateKey = observed != null
                        ? observed[rawOptionIndex].StateKey
                        : HotImportSupport.FormatLiveChoiceCardKey(rawCandidate);
                    if (string.Equals(rawStateKey, token.StateKey, StringComparison.Ordinal))
                        return rawCandidate;
                }
            }

            for (int m = 0; m < matchingIndices.Count; m++)
            {
                if (m == rawOccurrence)
                    continue;
                int optionIndex = matchingIndices[m];
                CardModel candidate = options[optionIndex];
                if (alreadySelected.Contains(candidate))
                    continue;
                string candidateStateKey = observed != null
                    ? observed[optionIndex].StateKey
                    : HotImportSupport.FormatLiveChoiceCardKey(candidate);
                if (string.Equals(candidateStateKey, token.StateKey, StringComparison.Ordinal))
                    return candidate;
            }
        }

        return rawOccurrence < matchingIndices.Count
            ? options[matchingIndices[rawOccurrence]]
            : null;
    }

    private static bool IsValidImplicitSelection(
        NativeChoiceRequest request,
        PlanCardChoice plan,
        IReadOnlyList<CardModel> selected)
    {
        if (request.Options.Count == 0)
            return selected.Count == 0;
        if (IsUnorderedImplicitChoiceSource(request, plan))
            return selected.Count == request.Options.Count && request.Options.All(selected.Contains);
        return selected.SequenceEqual(request.Options);
    }

    private static bool IsUnorderedImplicitChoiceSource(NativeChoiceRequest request, PlanCardChoice plan)
        => IsUnorderedChoiceSourceId(plan.SourceId) || IsUnorderedChoiceSourceId(request.SourceId);

    private static bool IsUnorderedChoiceSourceId(string sourceId)
        => sourceId is
            "FOREGONE_CONCLUSION_POWER"
            or "STRATAGEM_POWER"
            or "TOOLS_OF_THE_TRADE_POWER"
            or "TYRANNY_POWER"
            or "HIDDEN_DAGGERS"
            or "PREPARED"
            or "CHARGE"
            or "DREDGE"
            or "SEANCE"
            or "SCULPTING_STRIKE"
            or "ASHWATER"
            or "GAMBLERS_BREW"
            or "GUARDS"
            or "NEOWS_FURY"
            or "PURITY"
            or "GAMBLING_CHIP";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _driverCancellation?.Cancel();
        _driverCancellation?.Dispose();
        _driverCancellation = null;
        if (!_producerCompleted)
            _requests.Writer.TryComplete();
        ReleaseVisibleSurface();
        Detach();
    }

    private void Detach()
    {
        if (_detached)
            return;
        NativeChoiceRuntime.End(this);
        _detached = true;
    }
}

internal sealed class NativeChoiceSurfaceLock(
    NativeChoiceRequest request,
    Node surface,
    Task<IEnumerable<CardModel>> completion,
    Control blocker,
    NPlayerHand? hand,
    bool handUnhandledInput) : IDisposable
{
    private bool _disposed;
    private NativeChoiceOcclusionSettleGate _settleGate;
    private NativeChoiceSurfaceState _lastLoggedState = NativeChoiceSurfaceState.ExpectedVisible;
    private NativeChoiceOcclusionReason _lastLoggedReason = NativeChoiceOcclusionReason.None;

    public NativeChoiceRequest Request { get; } = request;
    public Node Surface { get; } = surface;
    public Task<IEnumerable<CardModel>> Completion { get; } = completion;

    public void SetInputBlocked(bool blocked)
    {
        if (_disposed || !GodotObject.IsInstanceValid(blocker))
            return;
        blocker.Visible = blocked;
        blocker.MouseFilter = blocked
            ? Control.MouseFilterEnum.Stop
            : Control.MouseFilterEnum.Ignore;
    }

    public bool ObserveLockedAssessment(NativeChoiceSurfaceAssessment assessment, string phase)
    {
        SetInputBlocked(assessment.State == NativeChoiceSurfaceState.ExpectedVisible);
        if (assessment.State != _lastLoggedState || assessment.OcclusionReason != _lastLoggedReason)
        {
            Entry.Logger.Info(
                $"[CombatSolver/Test] NATIVE_CHOICE_SURFACE sequence={Request.Sequence} " +
                $"surface={Request.Surface} phase={phase} state={assessment.State} reason={assessment.OcclusionReason}");
            _lastLoggedState = assessment.State;
            _lastLoggedReason = assessment.OcclusionReason;
        }
        return _settleGate.ObserveAndNeedsSettleFrame(assessment.State);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (GodotObject.IsInstanceValid(blocker))
        {
            blocker.GetParent()?.RemoveChild(blocker);
            blocker.QueueFree();
        }
        if (hand != null && GodotObject.IsInstanceValid(hand))
            hand.SetProcessUnhandledInput(handUnhandledInput);
    }
}

internal static class NativeChoiceSurface
{
    private const long SurfaceTimeoutMilliseconds = NativeChoiceWaitBudget.DefaultTimeoutMilliseconds;
    private const ulong OtherSurfaceMinimumOpenMilliseconds = 250;
    private const ulong MultiSelectStepMilliseconds = 150;
    private static readonly FieldInfo ChooseCardOptionsField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_cards")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_cards");
    private static readonly FieldInfo ChooseCardOpenedTicksField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_openedTicks")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_openedTicks");
    private static readonly FieldInfo ChooseCardCompletionField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_completionSource");
    private static readonly FieldInfo ChooseCardPeekButtonField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_peekButton")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_peekButton");

    private static readonly FieldInfo OverlayEntriesField = AccessTools.Field(typeof(NOverlayStack), "_overlays")
        ?? throw new MissingFieldException(typeof(NOverlayStack).FullName, "_overlays");
    private static readonly FieldInfo GridCompletionField = AccessTools.Field(typeof(NCardGridSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NCardGridSelectionScreen).FullName, "_completionSource");
    private static readonly FieldInfo GridPeekButtonField = AccessTools.Field(typeof(NCardGridSelectionScreen), "_peekButton")
        ?? throw new MissingFieldException(typeof(NCardGridSelectionScreen).FullName, "_peekButton");
    private static readonly FieldInfo HandCompletionField = AccessTools.Field(typeof(NPlayerHand), "_selectionCompletionSource")
        ?? throw new MissingFieldException(typeof(NPlayerHand).FullName, "_selectionCompletionSource");

    private static bool IsLive(Node node)
        => GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion() && node.IsInsideTree();

    private static bool IsHandKind(NativeChoiceSurfaceKind kind)
        => kind is NativeChoiceSurfaceKind.Hand or NativeChoiceSurfaceKind.HandUpgrade;

    public static bool IsVisible(NativeChoiceSurfaceKind kind)
        => Assess(kind, out _).State == NativeChoiceSurfaceState.ExpectedVisible;

    public static bool IsPresent(NativeChoiceSurfaceKind kind)
    {
        if (IsHandKind(kind))
            return NPlayerHand.Instance is { } hand && IsLive(hand) && hand.IsInCardSelection;
        return FindOverlaySurface(kind, out _, out _) != null;
    }

    internal static NativeChoiceSurfaceState GetState(
        NativeChoiceSurfaceKind kind,
        out Node? surface)
        => Assess(kind, out surface).State;

    internal static NativeChoiceSurfaceAssessment Assess(
        NativeChoiceSurfaceKind kind,
        out Node? surface)
    {
        bool isHand = IsHandKind(kind);
        bool isTopOfOverlayStack;
        bool hasOtherOverlayOnStack;
        if (isHand)
        {
            surface = NPlayerHand.Instance is { } hand && IsLive(hand) && hand.IsInCardSelection ? hand : null;
            isTopOfOverlayStack = false;
            hasOtherOverlayOnStack = HasAnyOverlayOnStack();
        }
        else
        {
            surface = FindOverlaySurface(kind, out isTopOfOverlayStack, out hasOtherOverlayOnStack);
        }

        bool surfacePresent = surface != null;
        bool surfaceVisibleInTree = surface is CanvasItem canvas && IsLive(canvas) && canvas.IsVisibleInTree();
        bool surfacePeeking = surface != null && IsSurfacePeeking(surface);
        NativeChoiceOcclusionReason globalOcclusion = DetectGlobalOcclusion();
        NativeChoiceSurfaceObservation observation = new(
            IsHandSurface: isHand,
            SurfacePresent: surfacePresent,
            SurfaceIsTopOfOverlayStack: isTopOfOverlayStack,
            SurfaceVisibleInTree: surfaceVisibleInTree,
            SurfacePeeking: surfacePeeking,
            HasOtherOverlayOnStack: hasOtherOverlayOnStack,
            GlobalOcclusion: globalOcclusion);
        return NativeChoiceGuards.AssessUnlockedSurface(observation);
    }

    private static NativeChoiceOcclusionReason DetectGlobalOcclusion()
    {
        if (NGame.Instance is { } game && GodotObject.IsInstanceValid(game))
        {
            if (game.FeedbackScreen is { } feedback && GodotObject.IsInstanceValid(feedback) && feedback.Visible)
                return NativeChoiceOcclusionReason.Feedback;
            if (game.InspectCardScreen is { } inspectCard && GodotObject.IsInstanceValid(inspectCard) && inspectCard.Visible)
                return NativeChoiceOcclusionReason.InspectCard;
            if (game.InspectRelicScreen is { } inspectRelic && GodotObject.IsInstanceValid(inspectRelic) && inspectRelic.Visible)
                return NativeChoiceOcclusionReason.InspectRelic;
        }
        if (NModalContainer.Instance is { } modal && GodotObject.IsInstanceValid(modal) && modal.OpenModal != null)
            return NativeChoiceOcclusionReason.Modal;
        if (NCapstoneContainer.Instance is { } capstone && GodotObject.IsInstanceValid(capstone) && capstone.InUse)
            return NativeChoiceOcclusionReason.Capstone;
        if (NMapScreen.Instance is { } map && GodotObject.IsInstanceValid(map) && map.IsOpen)
            return NativeChoiceOcclusionReason.Map;
        return NativeChoiceOcclusionReason.None;
    }

    private static bool IsSurfacePeeking(Node surface)
    {
        NPeekButton? peekButton = surface switch
        {
            NPlayerHand hand => hand.PeekButton,
            NChooseACardSelectionScreen => ChooseCardPeekButtonField.GetValue(surface) as NPeekButton,
            NCardGridSelectionScreen => GridPeekButtonField.GetValue(surface) as NPeekButton,
            _ => null,
        };
        return peekButton != null && GodotObject.IsInstanceValid(peekButton) && peekButton.IsPeeking;
    }

    internal static bool VerifyCoveredSurfaceWaitPolicyForTesting()
    {
        NativeChoiceWaitBudget budget = new(0, SurfaceTimeoutMilliseconds);
        NativeChoiceSurfaceAssessment visible = NativeChoiceGuards.AssessUnlockedSurface(new(
            IsHandSurface: false,
            SurfacePresent: true,
            SurfaceIsTopOfOverlayStack: true,
            SurfaceVisibleInTree: true,
            SurfacePeeking: false,
            HasOtherOverlayOnStack: false,
            GlobalOcclusion: NativeChoiceOcclusionReason.None));
        NativeChoiceSurfaceAssessment covered = NativeChoiceGuards.AssessUnlockedSurface(new(
            IsHandSurface: false,
            SurfacePresent: true,
            SurfaceIsTopOfOverlayStack: true,
            SurfaceVisibleInTree: false,
            SurfacePeeking: false,
            HasOtherOverlayOnStack: false,
            GlobalOcclusion: NativeChoiceOcclusionReason.Map));
        NativeChoiceSurfaceAssessment missing = NativeChoiceGuards.AssessUnlockedSurface(new(
            IsHandSurface: false,
            SurfacePresent: false,
            SurfaceIsTopOfOverlayStack: false,
            SurfaceVisibleInTree: false,
            SurfacePeeking: false,
            HasOtherOverlayOnStack: false,
            GlobalOcclusion: NativeChoiceOcclusionReason.None));
        return visible.State == NativeChoiceSurfaceState.ExpectedVisible
            && covered.State == NativeChoiceSurfaceState.CoveredByOtherOverlay
            && missing.State == NativeChoiceSurfaceState.Missing
            && !budget.AdvanceAndIsExpired(NativeChoiceSurfaceState.Missing, 10_000)
            && !budget.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, 70_000)
            && !budget.AdvanceAndIsExpired(NativeChoiceSurfaceState.Missing, 89_999)
            && budget.AdvanceAndIsExpired(NativeChoiceSurfaceState.Missing, 90_000);
    }

    public static async Task<NativeChoiceSurfaceLock> WaitAndLockAsync(
        NGame host,
        NativeChoiceRequest request,
        CancellationToken token)
    {
        NativeChoiceWaitBudget waitBudget = new(System.Environment.TickCount64, SurfaceTimeoutMilliseconds);
        NativeChoiceOcclusionSettleGate settleGate = default;
        NativeChoiceSurfaceState previousState = NativeChoiceSurfaceState.Missing;
        NativeChoiceOcclusionReason previousReason = NativeChoiceOcclusionReason.None;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = Assess(request.Surface, out Node? surface);
            bool needsSettle = settleGate.ObserveAndNeedsSettleFrame(assessment.State);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && surface != null && !needsSettle)
            {
                var completion = ReadSurfaceCompletion(surface);
                Control blocker = new()
                {
                    Name = $"CombatSolverChoiceBlocker{request.Sequence}",
                    MouseFilter = Control.MouseFilterEnum.Stop,
                    FocusMode = Control.FocusModeEnum.All,
                };
                surface.AddChild(blocker);
                blocker.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                blocker.MoveToFront();
                NPlayerHand? hand = surface as NPlayerHand;
                bool handUnhandledInput = hand?.IsProcessingUnhandledInput() ?? false;
                hand?.SetProcessUnhandledInput(false);
                blocker.CallDeferred(Control.MethodName.GrabFocus);
                return new NativeChoiceSurfaceLock(request, surface, completion, blocker, hand, handUnhandledInput);
            }
            if (assessment.State != NativeChoiceSurfaceState.ExpectedVisible && !request.IsPending)
            {
                throw new NativeChoiceSurfaceMismatchException("原生选牌请求在页面就绪前已结束。");
            }
            if (assessment.State != previousState || assessment.OcclusionReason != previousReason)
            {
                Entry.Logger.Info(
                    $"[CombatSolver/Test] NATIVE_CHOICE_SURFACE sequence={request.Sequence} " +
                    $"surface={request.Surface} phase=lock state={assessment.State} reason={assessment.OcclusionReason}");
                previousState = assessment.State;
                previousReason = assessment.OcclusionReason;
            }
            if (waitBudget.AdvanceAndIsExpired(assessment.State, System.Environment.TickCount64, chargeWhenVisible: false))
            {
                throw new NativeChoiceSurfaceTimeoutException(
                    $"30 秒内没有出现原生选牌页面 {request.Surface}（来源 {request.SourceId}）。");
            }
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static Task<IEnumerable<CardModel>> ReadSurfaceCompletion(Node surface)
    {
        FieldInfo field = surface switch
        {
            NChooseACardSelectionScreen => ChooseCardCompletionField,
            NPlayerHand => HandCompletionField,
            _ => GridCompletionField,
        };
        return ((TaskCompletionSource<IEnumerable<CardModel>>)field.GetValue(surface)!).Task;
    }

    public static async Task SelectAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        NativeChoiceRequest request,
        IReadOnlyList<CardModel> selected,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<IEnumerable<CardModel>> completion = surfaceLock.Completion;
        NativeChoiceWaitBudget commitBudget = new(System.Environment.TickCount64, SurfaceTimeoutMilliseconds);
        if (request.Surface == NativeChoiceSurfaceKind.ChooseCard)
        {
            await SelectChooseCardAsync(host, surfaceLock, selected, commitBudget, token);
            return;
        }

        await WaitLockedMillisecondsAsync(host, surfaceLock, OtherSurfaceMinimumOpenMilliseconds, commitBudget, token);
        await WaitForLockedSurfaceAsync(host, surfaceLock, commitBudget, token);
        if (!completion.IsCompleted)
        {
            switch (request.Surface)
            {
                case NativeChoiceSurfaceKind.SimpleGrid:
                case NativeChoiceSurfaceKind.CombatPile:
                    await SelectGridAsync(host, surfaceLock, selected, commitBudget, token);
                    break;
                case NativeChoiceSurfaceKind.Hand:
                case NativeChoiceSurfaceKind.HandUpgrade:
                    await SelectHandAsync(host, surfaceLock, selected, commitBudget, token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(request.Surface), request.Surface, null);
            }
        }
        RequireCompletedSelection(completion, selected);
        await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private static NativeChoiceSurfaceAssessment AssessLockedSurface(NativeChoiceSurfaceLock surfaceLock)
    {
        Node surface = surfaceLock.Surface;
        NativeChoiceRequest request = surfaceLock.Request;
        bool isHand = IsHandKind(request.Surface);
        bool surfaceLive = IsLive(surface);
        bool handSelectionValid = !isHand
            || (surface is NPlayerHand hand
                && surfaceLive
                && hand.IsInCardSelection
                && ReferenceEquals(ReadSurfaceCompletion(hand), surfaceLock.Completion));

        bool surfacePresent;
        bool surfaceIsTop;
        bool hasOtherOverlayOnStack;
        if (isHand)
        {
            surfacePresent = handSelectionValid;
            surfaceIsTop = false;
            hasOtherOverlayOnStack = HasAnyOverlayOnStack();
        }
        else
        {
            surfacePresent = FindLockedOverlayInStack(surface, out surfaceIsTop, out hasOtherOverlayOnStack);
        }

        bool surfaceVisibleInTree = surface is CanvasItem canvas && surfaceLive && canvas.IsVisibleInTree();
        bool surfacePeeking = surfaceLive && IsSurfacePeeking(surface);
        NativeChoiceOcclusionReason globalOcclusion = DetectGlobalOcclusion();
        NativeChoiceSurfaceObservation observation = new(
            IsHandSurface: isHand,
            SurfacePresent: surfacePresent,
            SurfaceIsTopOfOverlayStack: surfaceIsTop,
            SurfaceVisibleInTree: surfaceVisibleInTree,
            SurfacePeeking: surfacePeeking,
            HasOtherOverlayOnStack: hasOtherOverlayOnStack,
            GlobalOcclusion: globalOcclusion);
        NativeChoiceLockedSurfaceAssessment locked = NativeChoiceGuards.AssessLockedSurface(
            observation,
            surfaceLive: surfaceLive,
            requestPending: request.IsPending,
            handSelectionValid: handSelectionValid);
        if (locked.IsFatalMismatch)
            throw new NativeChoiceSurfaceMismatchException("原生选牌页面在计划提交前发生变化。");
        return new NativeChoiceSurfaceAssessment(locked.State, locked.OcclusionReason);
    }

    private static void AdvanceCommitBudgetOrThrow(
        NativeChoiceWaitBudget commitBudget,
        NativeChoiceSurfaceState state,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (commitBudget.AdvanceAndIsExpired(state, System.Environment.TickCount64, chargeWhenVisible: true))
            throw new NativeChoiceSurfaceTimeoutException("原生选牌页面在 30 秒内仍无法提交选择。");
    }

    private static async Task WaitForLockedSurfaceAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        while (!surfaceLock.Completion.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = AssessLockedSurface(surfaceLock);
            bool needsSettle = surfaceLock.ObserveLockedAssessment(assessment, "commit");
            AdvanceCommitBudgetOrThrow(commitBudget, assessment.State, token);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && !needsSettle)
                return;
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static async Task SelectChooseCardAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        IReadOnlyList<CardModel> selected,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        var screen = (NChooseACardSelectionScreen)surfaceLock.Surface;
        NativeChoiceRequest request = surfaceLock.Request;
        Task<IEnumerable<CardModel>> completion = surfaceLock.Completion;
        while (!completion.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = AssessLockedSurface(surfaceLock);
            bool needsSettle = surfaceLock.ObserveLockedAssessment(assessment, "commit");
            AdvanceCommitBudgetOrThrow(commitBudget, assessment.State, token);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && !needsSettle)
            {
                ulong openedAt = (ulong)ChooseCardOpenedTicksField.GetValue(screen)!;
                if (NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAt, Time.GetTicksMsec()))
                {
                    if (selected.Count > 0 || !request.CanSkip
                        || screen.GetNode<NChoiceSelectionSkipButton>("SkipButton").IsEnabled)
                    {
                        break;
                    }
                }
            }
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        if (!completion.IsCompleted)
        {
            var options = (IReadOnlyList<CardModel>)ChooseCardOptionsField.GetValue(screen)!;
            if (!options.SequenceEqual(request.Options, ReferenceEqualityComparer.Instance))
                throw new NativeChoiceSurfaceMismatchException("原生三选一页面的候选实例与当前选择请求不一致。");
            if (selected.Count == 0)
            {
                if (!request.CanSkip)
                    throw new InvalidOperationException("原生三选一页面不可跳过，但计划没有选择卡牌。");
                NChoiceSelectionSkipButton skip = screen.GetNode<NChoiceSelectionSkipButton>("SkipButton");
                skip.EmitSignal(NClickableControl.SignalName.Released, skip);
            }
            else
            {
                if (selected.Count != 1)
                    throw new InvalidOperationException($"原生三选一页面计划选择了 {selected.Count} 张牌。");
                NCardHolder holder = Descendants<NCardHolder>(screen)
                    .FirstOrDefault(candidate => ReferenceEquals(candidate.CardModel, selected[0]))
                    ?? throw new NativeChoicePlanMismatchException(
                        $"原生三选一页面没有 {selected[0].Id.Entry} 的卡牌节点。");
                holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
            }
        }

        if (!completion.IsCompletedSuccessfully)
            throw new NativeChoiceSurfaceMismatchException("原生三选一页面未接受计划选择。");
        RequireCompletedSelection(completion, selected);
    }

    private static void RequireCompletedSelection(Task<IEnumerable<CardModel>> completion, IReadOnlyList<CardModel> selected)
    {
        if (!completion.IsCompletedSuccessfully)
            throw new NativeChoiceSurfaceMismatchException("原生选牌页面未接受计划选择。");
        CardModel[] accepted = completion.GetAwaiter().GetResult().ToArray();
        if (accepted.Length != selected.Count || !accepted.All(card => selected.Contains(card, ReferenceEqualityComparer.Instance)))
            throw new NativeChoicePlanMismatchException("原生选牌页面接受的卡牌实例与计划不一致。");
    }

    private static async Task SelectGridAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        IReadOnlyList<CardModel> selected,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        Node surface = surfaceLock.Surface;
        NCardGrid grid = Descendants<NCardGrid>(surface).Single();
        Task<IEnumerable<CardModel>> completion = surfaceLock.Completion;
        var highlighted = (IEnumerable<CardModel>)AccessTools.Field(surface.GetType(), "_selectedCards").GetValue(surface)!;
        foreach (CardModel card in highlighted.ToArray())
        {
            NGridCardHolder? holder = await FindGridCardHolderAsync(host, surfaceLock, grid, card, commitBudget, token);
            if (holder == null || completion.IsCompleted)
                break;
            grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
        }
        for (int i = 0; i < selected.Count && !completion.IsCompleted; i++)
        {
            if (i != 0)
                await WaitLockedMillisecondsAsync(host, surfaceLock, MultiSelectStepMilliseconds, commitBudget, token);
            if (completion.IsCompleted)
                break;
            NGridCardHolder? holder = await FindGridCardHolderAsync(host, surfaceLock, grid, selected[i], commitBudget, token);
            if (holder == null || completion.IsCompleted)
                break;
            grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
        }

        if (surfaceLock.Request.RequireManualConfirmation && !completion.IsCompleted)
        {
            await ConfirmSelectionAsync(host, surfaceLock, "%Confirm", commitBudget, token);
        }
    }

    private static async Task<NGridCardHolder?> FindGridCardHolderAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        NCardGrid grid,
        CardModel card,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        await WaitForLockedSurfaceAsync(host, surfaceLock, commitBudget, token);
        if (surfaceLock.Completion.IsCompleted)
            return null;
        if (!IsLive(grid))
            throw new NativeChoiceSurfaceMismatchException("原生网格页面在计划提交前发生变化。");
        NGridCardHolder? holder = grid.CurrentlyDisplayedCardHolders
            .FirstOrDefault(candidate => ReferenceEquals(candidate.CardModel, card));
        if (holder != null)
            return holder;

        float top = grid.Get(NCardGrid.PropertyName.ScrollLimitTop).AsSingle();
        float bottom = grid.Get(NCardGrid.PropertyName.ScrollLimitBottom).AsSingle();
        int sweepSteps = Math.Max(1, surfaceLock.Request.Options.Count);
        for (int step = 1; step <= sweepSteps; step++)
        {
            await WaitForLockedSurfaceAsync(host, surfaceLock, commitBudget, token);
            if (surfaceLock.Completion.IsCompleted)
                return null;
            if (!IsLive(grid))
                throw new NativeChoiceSurfaceMismatchException("原生网格页面在计划提交前发生变化。");
            grid.SetScrollPosition(Mathf.Lerp(top, bottom, step / (float)sweepSteps));
            grid.Call(NCardGrid.MethodName.AllocateCardHolders);
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            await WaitForLockedSurfaceAsync(host, surfaceLock, commitBudget, token);
            if (surfaceLock.Completion.IsCompleted)
                return null;
            if (!IsLive(grid))
                throw new NativeChoiceSurfaceMismatchException("原生网格页面在计划提交前发生变化。");
            holder = grid.CurrentlyDisplayedCardHolders
                .FirstOrDefault(candidate => ReferenceEquals(candidate.CardModel, card));
            if (holder != null)
                return holder;
        }

        throw new NativeChoicePlanMismatchException(
            $"原生网格页面滚动完整个卡组后仍没有 {card.Id.Entry} 的卡牌节点。");
    }

    private static async Task SelectHandAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        IReadOnlyList<CardModel> selected,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        var hand = (NPlayerHand)surfaceLock.Surface;
        Task<IEnumerable<CardModel>> completion = surfaceLock.Completion;
        // Rebuild a selection that was highlighted before the solver locked the hand.
        var highlighted = (List<CardModel>)AccessTools.Field(typeof(NPlayerHand), "_selectedCards").GetValue(hand)!;
        CardModel[] highlightedCards = highlighted.ToArray();
        foreach (CardModel card in highlightedCards)
        {
            if (surfaceLock.Request.Surface == NativeChoiceSurfaceKind.HandUpgrade)
                hand.DeselectCard(NCard.Create(card) ?? throw new InvalidOperationException("原生升级选择无法创建取消选择的卡牌节点。"));
            else
                hand.GetNode<NSelectedHandCardContainer>("%SelectedHandCardContainer").DeselectCard(card);
        }
        if (NativeChoiceGuards.ShouldWaitAfterHandDeselect(highlightedCards.Length))
        {
            token.ThrowIfCancellationRequested();
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        for (int i = 0; i < selected.Count && !completion.IsCompleted; i++)
        {
            if (i != 0)
                await WaitLockedMillisecondsAsync(host, surfaceLock, MultiSelectStepMilliseconds, commitBudget, token);
            if (completion.IsCompleted)
                break;
            CardModel card = selected[i];
            NHandCardHolder? holder = await FindHandCardHolderAsync(host, surfaceLock, hand, card, commitBudget, token);
            if (holder == null || completion.IsCompleted)
                break;
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
        }
        if (!completion.IsCompleted)
        {
            await ConfirmSelectionAsync(host, surfaceLock, "%SelectModeConfirmButton", commitBudget, token);
        }
    }

    private static async Task<NHandCardHolder?> FindHandCardHolderAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        NPlayerHand hand,
        CardModel card,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        NativeChoiceWaitBudget holderBudget = new(
            System.Environment.TickCount64,
            NativeChoiceGuards.HandCardHolderRetryMilliseconds);
        while (!surfaceLock.Completion.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = AssessLockedSurface(surfaceLock);
            bool needsSettle = surfaceLock.ObserveLockedAssessment(assessment, "commit");
            long now = System.Environment.TickCount64;
            if (commitBudget.AdvanceAndIsExpired(assessment.State, now, chargeWhenVisible: true))
                throw new NativeChoiceSurfaceTimeoutException("原生选牌页面在 30 秒内仍无法提交选择。");
            bool holderExpired = holderBudget.AdvanceAndIsExpired(assessment.State, now, chargeWhenVisible: true);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && !needsSettle)
            {
                if (hand.GetCardHolder(card) is NHandCardHolder holder && IsLive(holder))
                    return holder;
                if (holderExpired)
                {
                    throw new NativeChoicePlanMismatchException(
                        $"原生手牌选择没有 {card.Id.Entry} 的卡牌节点。");
                }
            }
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        return null;
    }

    private static async Task ConfirmSelectionAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        string buttonPath,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        while (!surfaceLock.Completion.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = AssessLockedSurface(surfaceLock);
            bool needsSettle = surfaceLock.ObserveLockedAssessment(assessment, "commit");
            AdvanceCommitBudgetOrThrow(commitBudget, assessment.State, token);
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && !needsSettle)
            {
                NConfirmButton confirm = surfaceLock.Surface.GetNode<NConfirmButton>(buttonPath);
                if (confirm.IsEnabled)
                {
                    confirm.EmitSignal(NClickableControl.SignalName.Released, confirm);
                    return;
                }
            }
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static async Task WaitLockedMillisecondsAsync(
        NGame host,
        NativeChoiceSurfaceLock surfaceLock,
        ulong milliseconds,
        NativeChoiceWaitBudget commitBudget,
        CancellationToken token)
    {
        ulong lastTick = Time.GetTicksMsec();
        ulong unoccludedElapsed = 0;
        while (unoccludedElapsed < milliseconds && !surfaceLock.Completion.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            NativeChoiceSurfaceAssessment assessment = AssessLockedSurface(surfaceLock);
            bool needsSettle = surfaceLock.ObserveLockedAssessment(assessment, "commit");
            AdvanceCommitBudgetOrThrow(commitBudget, assessment.State, token);
            ulong currentTick = Time.GetTicksMsec();
            ulong delta = currentTick >= lastTick ? currentTick - lastTick : 0;
            lastTick = currentTick;
            if (assessment.State == NativeChoiceSurfaceState.ExpectedVisible && !needsSettle)
                unoccludedElapsed += delta;
            if (unoccludedElapsed >= milliseconds)
                break;
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    public static void Cancel(NativeChoiceSurfaceKind? kind)
    {
        if (kind is NativeChoiceSurfaceKind.Hand or NativeChoiceSurfaceKind.HandUpgrade)
        {
            NativeChoiceRuntime.CancelActiveHandSelection();
            return;
        }

        if (kind is not { } surfaceKind
            || FindOverlaySurface(surfaceKind, out _, out _) is not IOverlayScreen screen
            || NOverlayStack.Instance is not { } stack)
        {
            return;
        }
        stack.Remove(screen);
    }

    private static List<IOverlayScreen>? TryGetOverlayEntries()
    {
        if (NOverlayStack.Instance is not { } stack || !GodotObject.IsInstanceValid(stack))
            return null;
        return OverlayEntriesField.GetValue(stack) as List<IOverlayScreen>;
    }

    private static bool HasAnyOverlayOnStack()
        => TryGetOverlayEntries() is { Count: > 0 };

    private static Node? FindOverlaySurface(
        NativeChoiceSurfaceKind kind,
        out bool isTopOfOverlayStack,
        out bool hasOtherOverlayOnStack)
    {
        isTopOfOverlayStack = false;
        hasOtherOverlayOnStack = false;
        List<IOverlayScreen>? overlays = TryGetOverlayEntries();
        if (overlays == null || overlays.Count == 0)
            return null;

        for (int i = overlays.Count - 1; i >= 0; i--)
        {
            if (MatchesOverlayKind(overlays[i], kind) && overlays[i] is Node node && IsLive(node))
            {
                isTopOfOverlayStack = i == overlays.Count - 1;
                hasOtherOverlayOnStack = !isTopOfOverlayStack;
                return node;
            }
        }

        hasOtherOverlayOnStack = true;
        return null;
    }

    private static bool FindLockedOverlayInStack(
        Node surface,
        out bool isTopOfOverlayStack,
        out bool hasOtherOverlayOnStack)
    {
        isTopOfOverlayStack = false;
        hasOtherOverlayOnStack = false;
        List<IOverlayScreen>? overlays = TryGetOverlayEntries();
        if (overlays == null || overlays.Count == 0)
            return false;

        for (int i = overlays.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(overlays[i], surface))
            {
                isTopOfOverlayStack = i == overlays.Count - 1;
                hasOtherOverlayOnStack = !isTopOfOverlayStack;
                return true;
            }
        }

        hasOtherOverlayOnStack = true;
        return false;
    }

    private static bool MatchesOverlayKind(IOverlayScreen screen, NativeChoiceSurfaceKind kind)
        => kind switch
        {
            NativeChoiceSurfaceKind.ChooseCard => screen is NChooseACardSelectionScreen,
            NativeChoiceSurfaceKind.SimpleGrid => screen is NSimpleCardSelectScreen,
            NativeChoiceSurfaceKind.CombatPile => screen is NCombatPileCardSelectScreen,
            _ => false,
        };

    private static IEnumerable<T> Descendants<T>(Node node) where T : Node
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is T match)
                yield return match;
            foreach (T descendant in Descendants<T>(child))
                yield return descendant;
        }
    }
}

/// <summary>
/// 记录「保留卡牌随机数」暂停选牌期间玩家实际点选的选项，用于判断是否与已计算计划一致。
/// </summary>
internal sealed class NativeChoiceSelectionCapture : IDisposable
{
    private readonly Player _player;
    private readonly PlayerChoiceSynchronizer _synchronizer;
    private readonly CardModel[] _optionCards;
    private readonly uint?[] _optionNativeIds;
    private readonly string[] _optionModelIds;
    private bool _disposed;

    private NativeChoiceSelectionCapture(Player player, PlayerChoiceSynchronizer synchronizer, CardModel[] optionCards)
    {
        _player = player;
        _synchronizer = synchronizer;
        _optionCards = optionCards;
        _optionNativeIds = optionCards
            .Select(card => NetCombatCardDb.Instance.TryGetCardId(card, out uint id) ? (uint?)id : null)
            .ToArray();
        _optionModelIds = optionCards.Select(static card => card.Id.ToString()).ToArray();
    }

    public IReadOnlyList<NativeChoiceObservedOption>? SelectedOptions { get; private set; }
    public bool HasSelection => SelectedOptions != null;

    public static NativeChoiceSelectionCapture Begin(NativeChoiceRequest request)
    {
        request.RefreshLiveOptions();
        CardModel[] optionCards = request.Options.ToArray();
        PlayerChoiceSynchronizer synchronizer = RunManager.Instance.PlayerChoiceSynchronizer;
        NativeChoiceSelectionCapture capture = new(request.Player, synchronizer, optionCards);
        synchronizer.PlayerChoiceReceived += capture.OnChoice;
        return capture;
    }

    private void OnChoice(Player player, uint choiceId, NetPlayerChoiceResult result)
    {
        if (_disposed || !ReferenceEquals(player, _player))
            return;
        try
        {
            int[]? picks = result.type switch
            {
                PlayerChoiceType.Index => result.indexes?.ToArray(),
                PlayerChoiceType.CombatCard => result.combatCards?.Select(card =>
                    Array.FindIndex(_optionNativeIds, nativeId => nativeId == card.CombatCardIndex)).ToArray(),
                PlayerChoiceType.CanonicalCard => result.canonicalCards?.Select(card =>
                    Array.FindIndex(_optionModelIds, modelId => string.Equals(modelId, card.Id.ToString(), StringComparison.Ordinal))).ToArray(),
                _ => null,
            };
            if (picks == null || picks.Any(index => (uint)index >= (uint)_optionCards.Length))
                return;
            SelectedOptions = picks
                .Select(index => _optionCards[index])
                .Select(static card => new NativeChoiceObservedOption(
                    card.Id.Entry,
                    card.CurrentUpgradeLevel,
                    HotImportSupport.FormatLiveChoiceCardKey(card)))
                .ToArray();
            Unsubscribe();
        }
        catch (Exception exception)
        {
            Entry.Logger.Warn(
                $"[CombatSolver/Test] RETAIN_CARD_CHOICE_CAPTURE_FAILED exception={exception}");
        }
    }

    private void Unsubscribe()
    {
        if (_disposed)
            return;
        _disposed = true;
        _synchronizer.PlayerChoiceReceived -= OnChoice;
    }

    public void Dispose()
    {
        if (!_disposed)
            Unsubscribe();
    }
}

internal sealed class ChooseCardObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_choose_card";
    public static string Description => "观测原版战斗三选一卡牌页面";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(IReadOnlyList<CardModel>), typeof(Player), typeof(bool)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(IReadOnlyList<CardModel> cards, Player player, bool canSkip, out NativeChoiceRequest? __state)
        => __state = NativeChoiceRuntime.Observe(
            NativeChoiceSurfaceKind.ChooseCard,
            player,
            cards,
            0,
            1,
            cards.Count > 0,
            canSkip);
    public static void Postfix(Task __result, NativeChoiceRequest? __state)
    {
        if (__state != null) __state.Completion = __result;
    }
}

internal sealed class SimpleGridObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_simple_grid";
    public static string Description => "观测原版战斗卡牌网格页面";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGrid),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(IReadOnlyList<CardModel>), typeof(Player), typeof(CardSelectorPrefs)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(IReadOnlyList<CardModel> cardsIn, Player player, CardSelectorPrefs prefs, out NativeChoiceRequest? __state)
        => __state = NativeChoiceRuntime.Observe(
            NativeChoiceSurfaceKind.SimpleGrid,
            player,
            cardsIn,
            prefs.MinSelect,
            prefs.MaxSelect,
            cardsIn.Count > 0 && (prefs.RequireManualConfirmation || cardsIn.Count > prefs.MinSelect),
            requireManualConfirmation: prefs.RequireManualConfirmation,
            sourcePile: InferUniformCombatSourcePile(cardsIn));

    private static PileType InferUniformCombatSourcePile(IReadOnlyList<CardModel> cards)
    {
        if (cards.Count == 0)
            return PileType.None;
        PileType first = cards[0].Pile?.Type ?? PileType.None;
        if (first is not (PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust))
            return PileType.None;
        for (int i = 1; i < cards.Count; i++)
        {
            if ((cards[i].Pile?.Type ?? PileType.None) != first)
                return PileType.None;
        }
        return first;
    }
    public static void Postfix(Task __result, NativeChoiceRequest? __state)
    {
        if (__state != null) __state.Completion = __result;
    }
}

internal sealed class RewardGridObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_reward_grid";
    public static string Description => "观测原版战斗生成牌网格页面";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGridForRewards),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(List<CardCreationResult>), typeof(Player), typeof(CardSelectorPrefs)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(List<CardCreationResult> cards, Player player, CardSelectorPrefs prefs, out NativeChoiceRequest? __state)
    {
        IReadOnlyList<CardModel> options = cards.Select(result => result.Card).ToArray();
        __state = NativeChoiceRuntime.Observe(
            NativeChoiceSurfaceKind.SimpleGrid,
            player,
            options,
            prefs.MinSelect,
            prefs.MaxSelect,
            options.Count > 0 && (prefs.RequireManualConfirmation || options.Count > prefs.MinSelect),
            requireManualConfirmation: prefs.RequireManualConfirmation);
    }
    public static void Postfix(Task __result, NativeChoiceRequest? __state)
    {
        if (__state != null) __state.Completion = __result;
    }
}

internal sealed class CombatPileObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_combat_pile";
    public static string Description => "观测原版战斗牌堆选择页面";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromCombatPile),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(CardPile), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(
        CardPile pile,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        out DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
    {
        if (CombatManager.Instance.IsEnding || player.Creature.IsDead || !pile.IsCombatPile)
        {
            __state = null;
            return;
        }
        __state = NativeChoiceRuntime.BeginDeferredObservation(
            NativeChoiceSurfaceKind.CombatPile,
            player,
            () => (filter == null ? pile.Cards : pile.Cards.Where(filter)).ToArray(),
            prefs.MinSelect,
            prefs.MaxSelect,
            requireManualConfirmation: prefs.RequireManualConfirmation,
            sourcePile: pile.Type);
    }

    public static void Postfix(Task __result, DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
        => NativeChoiceRuntime.EndDeferredObservation(__state, __result);
}

internal sealed class HandObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_hand";
    public static string Description => "观测原版战斗手牌选择动画";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHand),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>), typeof(AbstractModel)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        AbstractModel source,
        out DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
    {
        if (CombatManager.Instance.IsOverOrEnding || player.Creature.IsDead)
        {
            __state = null;
            return;
        }
        __state = NativeChoiceRuntime.BeginDeferredObservation(
            NativeChoiceSurfaceKind.Hand,
            player,
            () => player.PlayerCombatState!.Hand.Cards.Where(filter ?? (_ => true)).ToArray(),
            prefs.MinSelect,
            prefs.MaxSelect,
            requireManualConfirmation: prefs.RequireManualConfirmation,
            sourceId: source?.Id.Entry ?? "",
            sourcePile: PileType.Hand);
    }

    public static void Postfix(Task __result, DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
        => NativeChoiceRuntime.EndDeferredObservation(__state, __result);
}

internal sealed class HandUpgradeObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_hand_upgrade";
    public static string Description => "观测原版战斗手牌升级页面";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForUpgrade),
            [typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(Player), typeof(AbstractModel)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(
        Player player,
        AbstractModel source,
        out DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
    {
        if (CombatManager.Instance.IsOverOrEnding)
        {
            __state = null;
            return;
        }
        __state = NativeChoiceRuntime.BeginDeferredObservation(
            NativeChoiceSurfaceKind.HandUpgrade,
            player,
            () => player.PlayerCombatState!.Hand.Cards.Where(card => card.IsUpgradable).ToArray(),
            1,
            1,
            requireManualConfirmation: false,
            sourceId: source?.Id.Entry ?? "",
            sourcePile: PileType.Hand);
    }

    public static void Postfix(Task __result, DeferredChoiceObservationGate<NativeChoiceRequest>? __state)
        => NativeChoiceRuntime.EndDeferredObservation(__state, __result);
}

internal sealed class HookPlayerChoiceBegunObservationPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_native_choice_hook_begun";
    public static string Description => "在回合准备等挂起选牌恢复时再采集实时牌堆候选";
    public static ModPatchTarget[] GetTargets() =>
    [
        new(
            typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.HookPlayerChoiceContext),
            nameof(MegaCrit.Sts2.Core.GameActions.Multiplayer.HookPlayerChoiceContext.SignalPlayerChoiceBegun),
            [typeof(Player), typeof(MegaCrit.Sts2.Core.Entities.Multiplayer.PlayerChoiceOptions)]),
    ];

    [HarmonyPriority(Priority.First)]
    public static void Postfix(Task __result)
        => NativeChoiceRuntime.TryAttachDeferredSignalBegun(__result);
}
