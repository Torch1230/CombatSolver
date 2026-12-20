using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotSearch;

internal struct HotRolloutStats
{
    public int RolloutCandidates;
    public int RolloutSteps;
    public int RolloutVictoriesFound;
    public int RolloutVictoriesPromoted;
    public int RolloutCapacityDrops;
    public bool NodeArenaLimitReached;
    public long RolloutElapsedTicks;
    public long RolloutAllocatedBytes;

    public readonly double RolloutElapsedMilliseconds
        => (double)RolloutElapsedTicks * 1000.0 / Stopwatch.Frequency;
}

internal readonly struct HotMiniRolloutResult
{
    public readonly long Score;
    public readonly int HpLost;
    public readonly int BoardInvestment;
    public readonly int SetupScore;
    public readonly int StrategyGoalHpCredit;
    public readonly int StrategyGoalCount;
    public readonly bool IsVictory;
    public readonly bool SummaryIsVictory;
    public readonly bool IsDefeat;
    public readonly bool IsEventDefeat;
    public readonly bool HasTheftLoss;
    public readonly byte DeathSaveUseCount;
    public readonly int StepsExecuted;

    public HotMiniRolloutResult(
        long score,
        int hpLost,
        int boardInvestment,
        bool isVictory,
        bool isDefeat,
        bool isEventDefeat,
        int stepsExecuted,
        int setupScore = 0,
        int strategyGoalHpCredit = 0,
        int strategyGoalCount = 0,
        bool hasTheftLoss = false,
        byte deathSaveUseCount = 0,
        bool? summaryIsVictory = null)
    {
        Score = score;
        HpLost = hpLost;
        BoardInvestment = boardInvestment;
        SetupScore = setupScore;
        StrategyGoalHpCredit = strategyGoalHpCredit;
        StrategyGoalCount = strategyGoalCount;
        IsVictory = isVictory;
        SummaryIsVictory = summaryIsVictory ?? isVictory;
        IsDefeat = isDefeat;
        IsEventDefeat = isEventDefeat;
        HasTheftLoss = hasTheftLoss;
        DeathSaveUseCount = deathSaveUseCount;
        StepsExecuted = stepsExecuted;
    }
}

/// <summary>
/// Turn-boundary zero-allocation 2-pilot deterministic fast rollout evaluator and exact victory promoter:
/// - Unpacks each shortlisted turn-boundary candidate into a worker-private <see cref="CombatHotState"/>
///   and simulates up to <c>horizonTurns</c> full turns in-place using exact <c>DrawPile</c> and <c>HotRng10</c>
///   (zero Pack, zero Hash, zero TT, zero Arena writes during rollout steps, zero paid potions).
/// - Runs 2 complementary 100% domain-agnostic pilots (zero card-ID rules):
///   Pilot A (Defensive/Tempo) and Pilot B (Setup-First), taking <c>max(Eval(A), Eval(B))</c> while honoring
///   unified centi-HP economic value <c>V</c> and treating <see cref="HotCombatOutcome.EventDefeat"/> strictly
///   below <see cref="HotCombatOutcome.Victory"/>.
/// - Records winning pilot suffixes into worker-private fixed buffers and replays promotable victories into
///   <see cref="HotNodeArena"/> and <c>victoriesOut</c> in strict deterministic <c>0..M-1</c> shortlist order,
///   guaranteeing 100% bit-exact DOP=1 vs DOP=8 determinism and exact <see cref="HotPlanMaterializer"/> parity.
/// - Also exposes <see cref="EvaluateChoiceProbe"/> for Stage 8D zero-allocation 1-2 turn choice shortlisting.
/// </summary>
internal sealed class HotRolloutEvaluator : IDisposable
{
    private const int MaxActionsPerRolloutTurn = 24;
    private const int MaxTotalRolloutSteps = 96;
    private const int MaxForcedTraceAttempts = 8;
    private const int MaxTraceChoicesPerPilot = 256;
    private const int ActionBufferSize = 128;
    private const int ChoiceBufferSize = 128;
    private const int InitialPromotedStepCapacity = 256;
    private const int InitialPromotedChoiceCapacity = 256;

    private enum RolloutPilotKind : byte
    {
        DefensiveTempo = 0,
        SetupFirst = 1,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HotRolloutTraceStep
    {
        public HotAction Action;
        public ushort CardUid;
        public ushort CardDefId;
        public uint TargetCombatId;
        public byte ChoiceCount;
        public int ChoiceOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HotRolloutCandidateResult
    {
        public long RolloutScore;
        public long CacheBaseScore;
        public ushort RolloutRank;
        public int OwnerWorker;
        public int PromotedStepStart;
        public int PromotedStepCount;
        public bool Completed;
        public bool HasPromotableVictory;
        public bool FromCache;
        public bool ForcePilotB;
        public byte CacheKind; // 0 = not cacheable, 1 = ongoing-clean offsetable, 2 = exact full key
        public HotRouteKey PromotedVictoryUpperBoundKey;
    }

    private const int RolloutCacheSets = 131_072;
    private const int RolloutCacheSetMask = RolloutCacheSets - 1;
    private const int RolloutCacheEntries = RolloutCacheSets * 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct HotRolloutCacheEntry
    {
        public ulong KeyLo;
        public ulong KeyHi;
        public long RolloutScore;   // EntryKind==1: unclamped base score (at cost=0, parentAction=0); EntryKind==2: final score
        public ulong FullPolicyFp;  // Used only when EntryKind == 2
        public int NetPotionCostCenti;
        public ushort ActionCount;
        public ushort PotionMask;
        public ushort RolloutRank;
        public byte HorizonAndMode; // bit 7 = Occupied, bits 3..6 = horizonTurns (0..15), bits 0..2 = evalMode (0..7)
        public byte EntryKind;      // 1 = ongoing-clean offsetable, 2 = exact full key
    }

    private const ulong AttackRelicMask = (1UL << (int)RelicCounterId.PenNib) | (1UL << (int)RelicCounterId.Nunchaku);
    private const ulong SkillRelicMask = 1UL << (int)RelicCounterId.TuningFork;
    private const ulong CardRelicMask = 1UL << (int)RelicCounterId.IronClub;
    private const ulong ExhaustRelicMask = 1UL << (int)RelicCounterId.JossPaper;
    private const ulong StarRelicMask = 1UL << (int)RelicCounterId.GalacticDust;
    private const ulong TurnTickRelicMask = (1UL << (int)RelicCounterId.HappyFlower)
        | (1UL << (int)RelicCounterId.FakeHappyFlower)
        | (1UL << (int)RelicCounterId.Pendulum)
        | (1UL << (int)RelicCounterId.PollinousCore);

    private struct FastTurnContext
    {
        public int UnblockedIncoming;
        public int MinSandpitTurns;
        public int SteamNextTurnThreat;
        public int EscalatingSteamThreat;
        public int PlayerStrength;
        public int PlayerDexterity;
        public int AliveEnemies;
        public int RevivingEnemies;
        public int SlothPlaysRemaining;
        public bool PlayerWeak;
        public bool PlayerFrail;
        public bool HasActiveScaling;
        public bool HasRetainHand;
        public bool PreservesExcessBlock;
        public bool HasStratagemPower;
        public bool HasHighCostOrXCardInLiveDeck;
        public ushort LiveThiefMask;
        public ushort LiveHopperFlutterMask;
        public ushort SteamPhase1NeedsWeakMask;
        public ushort SteamPhase0Mask;
        public bool HasLiveEscapingThief;
    }

    private struct HandUpgradeContext
    {
        public bool Active;
        public bool HasAffordableDraw;
        public bool HasUpgradableTarget;
        public int MinEnergyCost;
        public int MinStarCost;
    }

    private struct RolloutStrategyContext
    {
        public bool Active;
        public bool PureGrowthUnsatisfied;
        public bool RelicUnsatisfied;
        public ulong UnsatisfiedRelicMask;
        public int RelicDistance;
        public bool HasLethalInHand;
        public bool HoldLastEnemyLethal;
        public bool CardPlayTargetUnsatisfied;
        public bool HasEmptyPotionSlot;
        public bool HasAnyNonMinionEnemy;
        public int RemainingStrategyBudget;
    }

    private sealed class HotRolloutWorkspace
    {
        public CombatHotState BaseState;
        public CombatHotState RolloutState;
        public CombatHotState PreStepState;
        public readonly HotExecScratch Scratch = new();
        public readonly HotAction[] ActionBuf = new HotAction[ActionBufferSize];
        public readonly HotChoiceSelection[] ChoiceOptBuf = new HotChoiceSelection[ChoiceBufferSize];
        public readonly HotChoiceSelection[] StepChoiceBuf = new HotChoiceSelection[HotLimits.MaxChoicesPerAction];

        // Per-candidate fixed scratch traces for Pilot A and Pilot B (0 heap alloc per rollout).
        public readonly HotRolloutTraceStep[] TraceStepsA = new HotRolloutTraceStep[MaxTotalRolloutSteps];
        public readonly HotChoiceSelection[] TraceChoicesA = new HotChoiceSelection[MaxTraceChoicesPerPilot];
        public readonly HotRolloutTraceStep[] TraceStepsB = new HotRolloutTraceStep[MaxTotalRolloutSteps];
        public readonly HotChoiceSelection[] TraceChoicesB = new HotChoiceSelection[MaxTraceChoicesPerPilot];

        public HotColdSidecar? InjectedCold;
        public readonly HotRolloutTraceStep[] InjectedSteps = new HotRolloutTraceStep[MaxTotalRolloutSteps];
        public readonly HotChoiceSelection[] InjectedChoices = new HotChoiceSelection[MaxTraceChoicesPerPilot];

        // Per-wave compact slab holding only promotable victory traces discovered by this worker.
        public HotRolloutTraceStep[] PromotedSteps = new HotRolloutTraceStep[InitialPromotedStepCapacity];
        public int PromotedStepCount;
        public HotChoiceSelection[] PromotedChoices = new HotChoiceSelection[InitialPromotedChoiceCapacity];
        public int PromotedChoiceCount;

        public int WaveSteps;
        public int WaveVictoriesFound;
        public int WaveCapacityDrops;
        public long WaveAllocatedBytes;

        public void ResetWave()
        {
            PromotedStepCount = 0;
            PromotedChoiceCount = 0;
            WaveSteps = 0;
            WaveVictoriesFound = 0;
            WaveCapacityDrops = 0;
            WaveAllocatedBytes = 0;
        }

        public void Prepare(int rootCount)
        {
            int steps = rootCount * MaxTotalRolloutSteps;
            int choices = rootCount * MaxTraceChoicesPerPilot;
            if (PromotedSteps.Length < steps)
                PromotedSteps = new HotRolloutTraceStep[steps];
            if (PromotedChoices.Length < choices)
                PromotedChoices = new HotChoiceSelection[choices];
        }

        public int SavePromotedTrace(
            HotRolloutTraceStep[] srcSteps,
            int stepCount,
            HotChoiceSelection[] srcChoices)
        {
            if (stepCount <= 0)
                return -1;

            if (PromotedStepCount + stepCount > PromotedSteps.Length)
            {
                int next = Math.Max(PromotedSteps.Length * 2, PromotedStepCount + stepCount);
                Array.Resize(ref PromotedSteps, next);
            }
            int neededChoices = 0;
            for (int i = 0; i < stepCount; i++)
                neededChoices += srcSteps[i].ChoiceCount;
            if (PromotedChoiceCount + neededChoices > PromotedChoices.Length)
            {
                int next = Math.Max(PromotedChoices.Length * 2, PromotedChoiceCount + neededChoices);
                Array.Resize(ref PromotedChoices, next);
            }

            int stepStart = PromotedStepCount;
            for (int i = 0; i < stepCount; i++)
            {
                HotRolloutTraceStep step = srcSteps[i];
                int dstChoiceOffset = -1;
                if (step.ChoiceCount > 0)
                {
                    dstChoiceOffset = PromotedChoiceCount;
                    srcChoices.AsSpan(step.ChoiceOffset, step.ChoiceCount)
                        .CopyTo(PromotedChoices.AsSpan(dstChoiceOffset, step.ChoiceCount));
                    PromotedChoiceCount += step.ChoiceCount;
                }
                PromotedSteps[PromotedStepCount++] = new HotRolloutTraceStep
                {
                    Action = step.Action,
                    ChoiceCount = step.ChoiceCount,
                    ChoiceOffset = dstChoiceOffset,
                };
            }
            return stepStart;
        }
    }

    private readonly int _maxWorkers;
    private readonly HotRolloutWorkspace[] _workspaces;
    private HotRolloutCandidateResult[] _results;
    private int[] _jobRoots = new int[256];
    private readonly HotSearchWorkers _workers;
    private readonly bool _ownsWorkers;
    private readonly Action<int> _evaluateWorker;
    private HotNodeArena _jobNodes = null!;
    private PackedStateArena _jobStates = null!;
    private HotRules _jobRules = null!;
    private HotSearchPolicy _jobPolicy;
    private ulong _jobEvalPolicyFingerprint;
    private ulong _jobFullPolicyFingerprint;
    private HotEvalLookup _jobLookup;
    private HotEvalMode _jobMode;
    private int _jobHorizon;
    private bool _jobRelaxRunEndingOngoingHp;
    private int _jobCount;
    private int _jobWorkers;
    private int _nextJobIndex;
    private CancellationToken _jobCancellation;
    private HotRolloutCacheEntry[]? _rolloutCache;
    private HotRules? _rolloutCacheRules;
    private CombatHotState _commitState;
    private readonly HotExecScratch _commitScratch = new();
    private readonly HotSearchNode[] _stagedPromoteNodes = new HotSearchNode[MaxTotalRolloutSteps];
    private readonly int[] _stagedPromoteChoiceStarts = new int[MaxTotalRolloutSteps];
    private readonly byte[] _stagedPromoteChoiceCounts = new byte[MaxTotalRolloutSteps];
    private bool _disposed;

    public HotRolloutEvaluator(int maxDegreeOfParallelism) : this(maxDegreeOfParallelism, null)
    {
    }

    internal HotRolloutEvaluator(int maxDegreeOfParallelism, HotSearchWorkers? workers)
    {
        _maxWorkers = Math.Clamp(maxDegreeOfParallelism, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);
        _workspaces = new HotRolloutWorkspace[_maxWorkers];
        for (int i = 0; i < _maxWorkers; i++)
            _workspaces[i] = new HotRolloutWorkspace();
        _results = new HotRolloutCandidateResult[256];
        _workers = workers ?? new HotSearchWorkers(_maxWorkers);
        _ownsWorkers = workers == null;
        _evaluateWorker = EvaluateWorker;
    }

    /// <summary>
    /// Runs 2-pilot deterministic <paramref name="horizonTurns"/>-turn rollouts over
    /// <paramref name="shortlistNodeIds"/> across <c>1..DOP</c> worker-private workspaces, then commits
    /// <see cref="HotSearchNode.RolloutScore"/> and any promotable exact Victory suffixes in strict
    /// deterministic <c>0..shortlistNodeIds.Length-1</c> order.
    /// </summary>
    public void EvaluateTurnBoundary(
        ReadOnlySpan<int> shortlistNodeIds,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int horizonTurns,
        List<int> victoriesOut,
        ref HotRolloutStats stats,
        CancellationToken cancellationToken)
    {
        bool dummyHasBest = false;
        HotRouteKey dummyBestKey = default;
        EvaluateTurnBoundary(
            shortlistNodeIds,
            nodeArena,
            mainStateArena,
            rules,
            in policy,
            in evalLookup,
            evalMode,
            horizonTurns,
            victoriesOut,
            ref dummyHasBest,
            ref dummyBestKey,
            ref stats,
            cancellationToken);
    }

    internal void EvaluateTurnBoundary(
        ReadOnlySpan<int> shortlistNodeIds,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int horizonTurns,
        List<int> victoriesOut,
        ref bool runningHasBestVictory,
        ref HotRouteKey runningBestVictoryKey,
        ref HotRolloutStats stats,
        CancellationToken cancellationToken,
        bool relaxRunEndingOngoingHp = false)
    {
        int count = shortlistNodeIds.Length;
        if (count == 0 || horizonTurns <= 0)
            return;

        long startTicks = Stopwatch.GetTimestamp();
        EnsureResultCapacity(count);

        if (_rolloutCache == null)
        {
            _rolloutCache = new HotRolloutCacheEntry[RolloutCacheEntries];
            _rolloutCacheRules = rules;
        }
        else if (!ReferenceEquals(_rolloutCacheRules, rules))
        {
            Array.Clear(_rolloutCache);
            _rolloutCacheRules = rules;
        }

        int workerCount = _maxWorkers == 1 || count <= 2
            ? 1
            : Math.Min(_maxWorkers, count);

        bool omitMonsterLog = rules.CanOmitMonsterLogOverflow;
        for (int w = 0; w < workerCount; w++)
        {
            _workspaces[w].ResetWave();
            _workspaces[w].Scratch.OmitMonsterLogOverflow = omitMonsterLog;
        }

        PrepareBatch(count, workerCount);
        shortlistNodeIds.CopyTo(_jobRoots);
        _jobNodes = nodeArena;
        _jobStates = mainStateArena;
        _jobRules = rules;
        _jobPolicy = policy;
        _jobEvalPolicyFingerprint = policy.ComputeEvalCacheFingerprint(relaxRunEndingOngoingHp);
        _jobFullPolicyFingerprint = policy.ComputeCacheFingerprint(relaxRunEndingOngoingHp);
        _jobLookup = evalLookup;
        _jobMode = evalMode;
        _jobHorizon = horizonTurns;
        _jobRelaxRunEndingOngoingHp = relaxRunEndingOngoingHp;
        _jobCount = count;
        _jobWorkers = workerCount;
        _nextJobIndex = 0;
        _jobCancellation = cancellationToken;
        _workers.Run(workerCount, _evaluateWorker);

        cancellationToken.ThrowIfCancellationRequested();

        // Aggregate worker counters deterministically (0..workerCount-1).
        stats.RolloutCandidates += count;
        for (int w = 0; w < workerCount; w++)
        {
            HotRolloutWorkspace ws = _workspaces[w];
            stats.RolloutSteps += ws.WaveSteps;
            stats.RolloutVictoriesFound += ws.WaveVictoriesFound;
            stats.RolloutCapacityDrops += ws.WaveCapacityDrops;
            stats.RolloutAllocatedBytes += ws.WaveAllocatedBytes;
        }

        int promotedSteps = 0;
        int promotableWins = 0;
        for (int i = 0; i < count; i++)
        {
            ref readonly HotRolloutCandidateResult r = ref _results[i];
            if (!r.HasPromotableVictory)
                continue;
            if (runningHasBestVictory
                && !HotRouteQuality.IsBetter(in r.PromotedVictoryUpperBoundKey, in runningBestVictoryKey, in policy, includeOptionalPotionCost: true))
            {
                continue;
            }
            promotedSteps += r.PromotedStepCount;
            promotableWins++;
        }
        if (promotableWins > 0 && !nodeArena.TryPrepareBatch(promotedSteps, promotableWins * MaxTraceChoicesPerPilot))
        {
            stats.NodeArenaLimitReached = true;
            stats.RolloutCapacityDrops++;
            return;
        }
        if (promotableWins > 0)
            victoriesOut.EnsureCapacity(victoriesOut.Count + promotableWins);

        HotRolloutCacheEntry[] cache = _rolloutCache;
        ulong evalPolicyFp = _jobEvalPolicyFingerprint;
        ulong fullPolicyFp = _jobFullPolicyFingerprint;
        bool canCacheBatch = horizonTurns <= 15 && (uint)evalMode <= 7u;
        byte horizonAndMode = canCacheBatch
            ? (byte)(0x80 | ((horizonTurns & 0xF) << 3) | ((int)evalMode & 0x7))
            : (byte)0;

        // Strict deterministic commit order: 0 .. count - 1!
        for (int i = 0; i < count; i++)
        {
            int nodeId = shortlistNodeIds[i];
            ref readonly HotRolloutCandidateResult res = ref _results[i];
            if (!res.Completed)
                continue;

            ref HotSearchNode node = ref nodeArena.GetRef(nodeId);
            node.RolloutScore = res.RolloutScore;
            node.RolloutRank = res.RolloutRank;
            node.Flags |= HotNodeFlags.HasRolloutScore;

            if (canCacheBatch && res.CacheKind != 0 && !res.FromCache)
            {
                ComputeRolloutCacheKeys(in node.Hash, evalPolicyFp, res.ForcePilotB, out ulong keyLo, out ulong keyHi);
                int baseIdx = ComputeRolloutCacheSet(keyLo, keyHi, horizonAndMode) << 1;
                int netCostCenti = res.CacheKind == 2
                    ? HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(node.PotionStrategicCost, node.OptionalPaidPotionCount, in policy)
                    : 0;
                HotRolloutCacheEntry entry = new()
                {
                    KeyLo = keyLo,
                    KeyHi = keyHi,
                    RolloutScore = res.CacheBaseScore,
                    FullPolicyFp = res.CacheKind == 2 ? fullPolicyFp : 0UL,
                    NetPotionCostCenti = netCostCenti,
                    ActionCount = res.CacheKind == 2 ? node.ActionCount : (ushort)0,
                    PotionMask = res.CacheKind == 2 ? node.PotionMask : (ushort)0,
                    RolloutRank = res.RolloutRank,
                    HorizonAndMode = horizonAndMode,
                    EntryKind = res.CacheKind,
                };
                ref HotRolloutCacheEntry w0 = ref cache[baseIdx];
                if (w0.HorizonAndMode == horizonAndMode && w0.KeyLo == keyLo && w0.KeyHi == keyHi && w0.EntryKind == entry.EntryKind)
                {
                    w0 = entry;
                }
                else
                {
                    cache[baseIdx + 1] = w0;
                    w0 = entry;
                }
            }

            if (res.HasPromotableVictory && res.PromotedStepCount > 0)
            {
                if (runningHasBestVictory
                    && !HotRouteQuality.IsBetter(in res.PromotedVictoryUpperBoundKey, in runningBestVictoryKey, in policy, includeOptionalPotionCost: true))
                {
                    continue;
                }

                HotRolloutWorkspace ownerWs = _workspaces[res.OwnerWorker];
                int prevVictories = victoriesOut.Count;
                if (TryPromoteRolloutVictory(
                    nodeId,
                    ownerWs,
                    res.PromotedStepStart,
                    res.PromotedStepCount,
                    nodeArena,
                    mainStateArena,
                    rules,
                    in policy,
                    in evalLookup,
                    evalMode,
                    victoriesOut))
                {
                    stats.RolloutVictoriesPromoted++;
                    if (victoriesOut.Count > prevVictories)
                    {
                        HotRouteKey exactKey = HotRouteQuality.Capture(in nodeArena.GetRef(victoriesOut[^1]), in policy);
                        if (!runningHasBestVictory
                            || HotRouteQuality.IsBetter(in exactKey, in runningBestVictoryKey, in policy, includeOptionalPotionCost: true))
                        {
                            runningHasBestVictory = true;
                            runningBestVictoryKey = exactKey;
                        }
                    }
                }
            }
        }

        stats.RolloutElapsedTicks += Stopwatch.GetTimestamp() - startTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ComputeRolloutCacheKeys(
        in HotHash128 stateHash,
        ulong evalPolicyFingerprint,
        bool forcePilotB,
        out ulong keyLo,
        out ulong keyHi)
    {
        ulong mix = forcePilotB ? (evalPolicyFingerprint ^ 0xD6E8FEB86659FD93UL) : evalPolicyFingerprint;
        keyLo = stateHash.Lo ^ mix;
        keyHi = stateHash.Hi ^ unchecked(mix * 0x9E3779B97F4A7C15UL);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeRolloutCacheSet(
        ulong keyLo,
        ulong keyHi,
        byte horizonAndMode)
    {
        unchecked
        {
            ulong h = keyLo
                ^ (keyHi * 0xBF58476D1CE4E5B9UL)
                ^ ((ulong)horizonAndMode * 0x94D049BB133111EBUL);
            h ^= h >> 29;
            return (int)(h & RolloutCacheSetMask);
        }
    }

    /// <summary>
    /// Shared zero-allocation 1-2 turn greedy rollout probe for Stage 8D choice shortlisting (#294 Pillar 3).
    /// Plays out the remainder of the current turn plus up to <paramref name="maxTurnsAhead"/> subsequent turns
    /// using the exact deterministic <c>DrawPile</c> and <c>HotRng10</c>, with zero paid potions and no recursion.
    /// </summary>
    internal static HotMiniRolloutResult EvaluateChoiceProbe(
        in CombatHotState postChoiceState,
        HotColdSidecar? postChoiceCold,
        ref CombatHotState probeState,
        HotExecScratch probeScratch,
        HotAction[] probeActionBuf,
        HotChoiceSelection[] probeChoiceBuf,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int maxTurnsAhead,
        int parentNetPotionCostCenti = 0,
        int parentActionCount = 0,
        bool relaxRunEndingOngoingHp = false)
    {
        CombatHotState.CopyLiveFrom(in postChoiceState, ref probeState);
        HotParallelExpander.AssignDeterministicCardUids(ref probeState);
        CombatHotState preStepState = default;
        return EvaluateChoiceProbeInPlace(
            ref probeState,
            ref preStepState,
            postChoiceCold,
            probeScratch,
            probeActionBuf,
            probeChoiceBuf,
            rules,
            in policy,
            in evalLookup,
            evalMode,
            maxTurnsAhead,
            parentNetPotionCostCenti,
            parentActionCount,
            relaxRunEndingOngoingHp);
    }

    /// <summary>
    /// In-place zero-copy variant of <see cref="EvaluateChoiceProbe"/>: mutates caller-owned
    /// <paramref name="probeState"/> (which already has deterministic CardUids assigned) and reuses
    /// caller-owned <paramref name="preStepState"/> without stack zero-initializing 17 KiB per call.
    /// </summary>
    internal static HotMiniRolloutResult EvaluateChoiceProbeInPlace(
        ref CombatHotState probeState,
        ref CombatHotState preStepState,
        HotColdSidecar? postChoiceCold,
        HotExecScratch probeScratch,
        HotAction[] probeActionBuf,
        HotChoiceSelection[] probeChoiceBuf,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int maxTurnsAhead,
        int parentNetPotionCostCenti = 0,
        int parentActionCount = 0,
        bool relaxRunEndingOngoingHp = false)
    {
        HotColdSidecar? cold = postChoiceCold;
        Span<HotChoiceSelection> stepChoices = stackalloc HotChoiceSelection[HotLimits.MaxChoicesPerAction];

        int clampedTurns = Math.Clamp(maxTurnsAhead, 0, 4);
        int stepsExecuted = 0;

        bool prevOmitMonsterLog = probeScratch.OmitMonsterLogOverflow;
        probeScratch.OmitMonsterLogOverflow = rules.CanOmitMonsterLogOverflow;
        try
        {
            // Play remainder of current turn (+ EndTurn) plus clampedTurns subsequent full turns.
            int totalTurnSlots = clampedTurns + 1;

            for (int t = 0; t < totalTurnSlots; t++)
            {
                if (probeState.TerminalOutcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in probeState))
                    break;

                bool turnEnded = PlaySinglePilotTurn(
                    ref probeState,
                    ref cold,
                    ref preStepState,
                    probeScratch,
                    probeActionBuf,
                    probeChoiceBuf,
                    stepChoices,
                    rules,
                    in policy,
                    in evalLookup,
                    RolloutPilotKind.DefensiveTempo,
                    recordTrace: false,
                    traceSteps: null,
                    traceChoices: null,
                    ref stepsExecuted,
                    out int traceStepsDummy,
                    out int traceChoicesDummy,
                    traceStepOffset: 0,
                    traceChoiceOffset: 0);
                _ = traceStepsDummy;
                _ = traceChoicesDummy;

                if (!turnEnded)
                    break;
                if (stepsExecuted >= MaxTotalRolloutSteps)
                    break;
            }
        }
        catch (HotCapacityExceededException)
        {
            // Evaluate best reached valid state without throwing.
        }
        finally
        {
            probeScratch.OmitMonsterLogOverflow = prevOmitMonsterLog;
        }

        HotFastSummary summary = HotEvaluator.ExtractStage1(in probeState, in policy);
        HotEvaluator.EvaluateState(
            in probeState,
            cold,
            rules,
            in policy,
            in evalLookup,
            in summary,
            parentNetPotionCostCenti,
            parentActionCount + stepsExecuted,
            evalMode,
            out HotEvalFeatures features,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);

        bool probeIsVictory = summary.IsVictory
            && probeState.TerminalOutcome == HotCombatOutcome.Victory
            && (probeState.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) == 0
            && (!policy.HasCardPlayTargets || summary.AllCardPlayTargetsSatisfied);
        bool probeTheftLost = policy.TheftPolicy == SolverTheftPolicy.PreserveResources
            && (probeIsVictory
                ? (summary.OutstandingStolen > 0 || summary.ForfeitsGold || features.HasTheftEscaped)
                : (features.HasTheftEscaped || summary.ForfeitsGold));

        return new HotMiniRolloutResult(
            score: features.Score,
            hpLost: summary.HpLost,
            boardInvestment: features.BoardInvestment,
            isVictory: probeIsVictory,
            isDefeat: summary.IsDefeat,
            isEventDefeat: summary.IsEventDefeat,
            stepsExecuted: stepsExecuted,
            setupScore: features.SetupScore,
            strategyGoalHpCredit: policy.HasAnyStrategyTargets ? summary.StrategyGoalHpCredit : 0,
            strategyGoalCount: policy.HasAnyStrategyTargets ? summary.StrategyGoalCount : 0,
            hasTheftLoss: probeTheftLost,
            deathSaveUseCount: summary.DeathSaveUseCount,
            summaryIsVictory: summary.IsVictory);
    }

    private static void EvaluateCandidate(
        HotRolloutWorkspace ws,
        int workerIdx,
        int nodeId,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        ulong evalPolicyFingerprint,
        ulong fullPolicyFingerprint,
        HotRolloutCacheEntry[]? rolloutCache,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int horizonTurns,
        bool relaxRunEndingOngoingHp,
        out HotRolloutCandidateResult result)
    {
        result = default;

        ref readonly HotSearchNode parent = ref nodeArena.GetRef(nodeId);
        if (parent.IsTerminal || parent.StateHandle.Length <= 0)
            return;

        ushort missingForced = (ushort)(policy.ForcedPotionSlotMask & ~parent.PotionMask);
        bool canInject = RequiresForcedPilotB(parent.PotionMask, rules, in policy);

        bool canLookupCache = rolloutCache != null && horizonTurns <= 15 && (uint)evalMode <= 7u;
        if (canLookupCache)
        {
            ComputeRolloutCacheKeys(in parent.Hash, evalPolicyFingerprint, canInject, out ulong keyLo, out ulong keyHi);
            byte horizonAndMode = (byte)(0x80 | ((horizonTurns & 0xF) << 3) | ((int)evalMode & 0x7));
            int baseIdx = ComputeRolloutCacheSet(keyLo, keyHi, horizonAndMode) << 1;
            int netCostCenti = -1;

            for (int way = 0; way < 2; way++)
            {
                ref readonly HotRolloutCacheEntry e = ref rolloutCache![baseIdx + way];
                if (e.HorizonAndMode != horizonAndMode || e.KeyLo != keyLo || e.KeyHi != keyHi)
                    continue;

                if (e.EntryKind == 1)
                {
                    if (netCostCenti < 0)
                    {
                        netCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                            parent.PotionStrategicCost, parent.OptionalPaidPotionCount, in policy);
                    }
                    long adjusted = e.RolloutScore
                        - (long)netCostCenti * HotEvaluator.GetOngoingPotionWeightPerCenti(evalMode)
                        - (long)parent.ActionCount * 5L;
                    result = new HotRolloutCandidateResult
                    {
                        RolloutScore = Math.Clamp(adjusted, -50_000_000L, 100_000_000L),
                        RolloutRank = e.RolloutRank,
                        Completed = true,
                        FromCache = true,
                    };
                    return;
                }

                if (e.EntryKind == 2
                    && e.FullPolicyFp == fullPolicyFingerprint
                    && e.ActionCount == parent.ActionCount
                    && e.PotionMask == parent.PotionMask)
                {
                    if (netCostCenti < 0)
                    {
                        netCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                            parent.PotionStrategicCost, parent.OptionalPaidPotionCount, in policy);
                    }
                    if (e.NetPotionCostCenti == netCostCenti)
                    {
                        result = new HotRolloutCandidateResult
                        {
                            RolloutScore = e.RolloutScore,
                            RolloutRank = e.RolloutRank,
                            Completed = true,
                            FromCache = true,
                        };
                        return;
                    }
                }
            }
        }

        HotStatePacker.Unpack(mainStateArena.GetSpan(parent.StateHandle), ref ws.BaseState);
        if (ws.BaseState.TerminalOutcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in ws.BaseState))
            return;

        // RO-02: assign deterministic non-zero CardUids once on the unpacked (already canonicalized)
        // base state so rollout steps only re-canonicalize lazily when a choice screen triggers.
        HotParallelExpander.AssignDeterministicCardUids(ref ws.BaseState);

        bool parentSatisfiesHardPotions = CanPromotePotionFreeSuffix(in parent, in policy);
        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        bool recordTrace = parentSatisfiesHardPotions || canInject;

        int effectiveHorizon = horizonTurns;
        int maxRolloutSteps = MaxTotalRolloutSteps;
        if (horizonTurns > 3 && GetHighHpSteamPhase0EffectiveHp(in ws.BaseState, in policy, in evalLookup) > 120)
        {
            effectiveHorizon = 3;
            maxRolloutSteps = 48;
        }

        // Pilot A: Defensive / Tempo (shifts to non-lethal Thief-Kill Offense under PreserveResources)
        bool okA = RunPilotFromBase(
            ws,
            in parent,
            rules,
            in policy,
            in evalLookup,
            evalMode,
            effectiveHorizon,
            RolloutPilotKind.DefensiveTempo,
            recordTrace: recordTrace,
            ws.TraceStepsA,
            ws.TraceChoicesA,
            out long scoreA,
            out bool victoryA,
            out bool defeatA,
            out bool eventDefeatA,
            out byte deathSavesA,
            out int stolenA,
            out bool forfeitsA,
            out bool theftLostA,
            out bool ongoingIrrecoverableTheftA,
            out long vCentiA,
            out int goalCreditA,
            out int goalCountA,
            out int endTurnA,
            out int traceLenA,
            out int stepsA,
            out bool cleanWinA,
            out HotFastSummary summaryA,
            out bool ongoingCleanA,
            out long ongoingBaseScoreA,
            maxRolloutSteps,
            relaxRunEndingOngoingHp);

        // RO-02: Smart Pilot B skip when Pilot A already achieved a clean zero-loss, zero-death-save,
        // zero-theft-loss, all-strategy-targets-satisfied victory, or when no setup/power/engine/debuff/retain
        // cards exist in live piles (and neither strategy targets nor PreserveResources require Pilot B).
        bool skipPilotB = !canInject && okA
            && (cleanWinA
                || (!policy.HasAnyStrategyTargets
                    && !preserveTheft
                    && !evalLookup.HasPaelsTears
                    && !evalLookup.HasIceCream
                    && !HasSetupFirstRelevantCards(in ws.BaseState, rules, in evalLookup)));

        bool okB = false;
        long scoreB = 0;
        bool victoryB = false;
        bool defeatB = false;
        bool eventDefeatB = false;
        byte deathSavesB = 0;
        int stolenB = 0;
        bool forfeitsB = false;
        bool theftLostB = false;
        bool ongoingIrrecoverableTheftB = false;
        long vCentiB = 0;
        int goalCreditB = 0;
        int goalCountB = 0;
        int endTurnB = 0;
        int traceLenB = 0;
        int stepsB = 0;
        HotFastSummary summaryB = default;
        bool ongoingCleanB = false;
        long ongoingBaseScoreB = 0;

        if (!skipPilotB)
        {
            // Pilot B: Setup-First
            okB = RunPilotFromBase(
                ws,
                in parent,
                rules,
                in policy,
                in evalLookup,
                evalMode,
                effectiveHorizon,
                RolloutPilotKind.SetupFirst,
                recordTrace: recordTrace,
                ws.TraceStepsB,
                ws.TraceChoicesB,
                out scoreB,
                out victoryB,
                out defeatB,
                out eventDefeatB,
                out deathSavesB,
                out stolenB,
                out forfeitsB,
                out theftLostB,
                out ongoingIrrecoverableTheftB,
                out vCentiB,
                out goalCreditB,
                out goalCountB,
                out endTurnB,
                out traceLenB,
                out stepsB,
                out _,
                out summaryB,
                out ongoingCleanB,
                out ongoingBaseScoreB,
                maxRolloutSteps,
                relaxRunEndingOngoingHp);
        }

        ws.WaveSteps += stepsA + stepsB;

        if (!okA && !okB)
            return;

        bool chooseB;
        if (!okA)
        {
            chooseB = true;
        }
        else if (!okB)
        {
            chooseB = false;
        }
        else
        {
            ushort rankA = GetPilotOutcomeRank(preserveTheft, victoryA, defeatA, eventDefeatA, deathSavesA, theftLostA, ongoingIrrecoverableTheftA);
            ushort rankB = GetPilotOutcomeRank(preserveTheft, victoryB, defeatB, eventDefeatB, deathSavesB, theftLostB, ongoingIrrecoverableTheftB);
            if (rankA != rankB)
                chooseB = rankB > rankA;
            else if (victoryA && victoryB)
                chooseB = IsBetterVictory(
                    preserveTheft,
                    deathSavesB, stolenB, forfeitsB, vCentiB, goalCreditB, goalCountB, endTurnB, scoreB,
                    deathSavesA, stolenA, forfeitsA, vCentiA, goalCreditA, goalCountA, endTurnA, scoreA);
            else
                chooseB = scoreB > scoreA;
        }

        long bestScore = chooseB ? scoreB : scoreA;
        bool foundVictory = victoryA || victoryB;
        if (foundVictory)
            ws.WaveVictoriesFound++;

        int promotedStart = -1;
        int promotedCount = 0;
        bool hasPromotable = false;
        HotRouteKey promotedUpperBoundKey = default;

        if (foundVictory && parentSatisfiesHardPotions)
        {
            // When both pilots win, rank strictly by (DeathSaveUseCount ASC, [PreserveResources: TheftLoss ASC],
            // vCenti DESC, StrategyGoalHpCredit DESC, StrategyGoalCount DESC, Turn ASC).
            bool promoteB = victoryB
                && (!victoryA || IsBetterVictory(
                    preserveTheft,
                    deathSavesB, stolenB, forfeitsB, vCentiB, goalCreditB, goalCountB, endTurnB, scoreB,
                    deathSavesA, stolenA, forfeitsA, vCentiA, goalCreditA, goalCountA, endTurnA, scoreA));
            if (promoteB && traceLenB <= 0 && victoryA && traceLenA > 0)
                promoteB = false;
            else if (!promoteB && traceLenA <= 0 && victoryB && traceLenB > 0)
                promoteB = true;
            int chosenTraceLen = promoteB ? traceLenB : traceLenA;
            if (chosenTraceLen > 0)
            {
                HotRolloutTraceStep[] srcSteps = promoteB ? ws.TraceStepsB : ws.TraceStepsA;
                HotChoiceSelection[] srcChoices = promoteB ? ws.TraceChoicesB : ws.TraceChoicesA;
                promotedStart = ws.SavePromotedTrace(srcSteps, chosenTraceLen, srcChoices);
                if (promotedStart >= 0)
                {
                    promotedCount = chosenTraceLen;
                    hasPromotable = true;
                    ref readonly HotFastSummary winSummary = ref (promoteB ? ref summaryB : ref summaryA);
                    promotedUpperBoundKey = BuildPromotedVictoryUpperBoundKey(
                        in winSummary,
                        in parent,
                        in policy,
                        extraPotionMask: 0,
                        extraExplicitPotions: 0,
                        promotedCount);
                }
            }
        }

        if (foundVictory && canInject)
        {
            int attempts = 0;
            if ((victoryA && TryInjectForcedTrace(ws, in parent, rules, in policy, missingForced,
                    ws.TraceStepsA, ws.TraceChoicesA, traceLenA, ref attempts, out promotedCount))
                || (victoryB && TryInjectForcedTrace(ws, in parent, rules, in policy, missingForced,
                    ws.TraceStepsB, ws.TraceChoicesB, traceLenB, ref attempts, out promotedCount)))
            {
                promotedStart = ws.SavePromotedTrace(ws.InjectedSteps, promotedCount, ws.InjectedChoices);
                hasPromotable = promotedStart >= 0;
            }
        }

        ushort rank = chooseB
            ? GetPilotOutcomeRank(preserveTheft, victoryB, defeatB, eventDefeatB, deathSavesB, theftLostB, ongoingIrrecoverableTheftB)
            : GetPilotOutcomeRank(preserveTheft, victoryA, defeatA, eventDefeatA, deathSavesA, theftLostA, ongoingIrrecoverableTheftA);
        if (!parentSatisfiesHardPotions && foundVictory)
        {
            if (hasPromotable)
            {
                HotFastSummary injected = HotEvaluator.ExtractStage1(in ws.RolloutState, in policy);
                int netCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                    parent.PotionStrategicCost, parent.OptionalPaidPotionCount, in policy);
                HotEvaluator.EvaluateState(in ws.RolloutState, ws.InjectedCold, rules, in policy, in evalLookup,
                    in injected, netCostCenti, parent.ActionCount + promotedCount, evalMode, out HotEvalFeatures evaluation);
                rank = HotOutcomeRank.Get(true, false, false, injected.DeathSaveUseCount,
                    preserveTheft && (evaluation.HasTheftEscaped || injected.ForfeitsGold || injected.OutstandingStolen > 0));
                bestScore = evaluation.Score;
                byte injectedExplicit = (byte)System.Numerics.BitOperations.PopCount((uint)missingForced);
                promotedUpperBoundKey = BuildPromotedVictoryUpperBoundKey(
                    in injected,
                    in parent,
                    in policy,
                    extraPotionMask: missingForced,
                    extraExplicitPotions: injectedExplicit,
                    promotedCount);
                ws.InjectedCold = null;
            }
            else
            {
                rank = parent.SearchRank(false, preserveTheft);
                bestScore = Math.Clamp(parent.Score, -50_000_000L, 100_000_000L);
            }
        }

        byte cacheKind = 0;
        long cacheBaseScore = bestScore;
        if (!foundVictory && okA && (skipPilotB || okB))
        {
            if (ongoingCleanA && (skipPilotB || ongoingCleanB))
            {
                cacheKind = 1;
                cacheBaseScore = skipPilotB ? ongoingBaseScoreA : Math.Max(ongoingBaseScoreA, ongoingBaseScoreB);
            }
            else if (chooseB ? ongoingCleanB : ongoingCleanA)
            {
                cacheKind = 1;
                cacheBaseScore = chooseB ? ongoingBaseScoreB : ongoingBaseScoreA;
            }
            else
            {
                cacheKind = 2;
                cacheBaseScore = bestScore;
            }
        }

        result = new HotRolloutCandidateResult
        {
            RolloutScore = bestScore,
            CacheBaseScore = cacheBaseScore,
            RolloutRank = rank,
            OwnerWorker = workerIdx,
            PromotedStepStart = promotedStart,
            PromotedStepCount = promotedCount,
            Completed = true,
            HasPromotableVictory = hasPromotable,
            FromCache = false,
            ForcePilotB = canInject,
            CacheKind = cacheKind,
            PromotedVictoryUpperBoundKey = promotedUpperBoundKey,
        };
    }

    private static HotRouteKey BuildPromotedVictoryUpperBoundKey(
        in HotFastSummary summary,
        in HotSearchNode parent,
        in HotSearchPolicy policy,
        ushort extraPotionMask,
        byte extraExplicitPotions,
        int promotedCount)
    {
        HotNodeFlags flags = HotNodeFlags.IsTerminal | HotNodeFlags.RolloutPromoted;
        if (summary.DeathSaveUseCount > 0) flags |= HotNodeFlags.HasDeathSave;
        if (summary.ForfeitsGold) flags |= HotNodeFlags.ForfeitsGold;
        if (summary.AllGrowthTargetsSatisfied) flags |= HotNodeFlags.AllGrowthTargetsSatisfied;
        if (summary.AllRelicTargetsSatisfied) flags |= HotNodeFlags.AllRelicTargetsSatisfied;

        HotSearchNode optimistic = new()
        {
            Score = long.MaxValue,
            HpLost = summary.HpLost,
            HpRecovered = summary.HpRecovered,
            PlayerHp = summary.PlayerHp,
            EnemyHp = summary.EnemyHpSum,
            PlayerMaxHpDelta = (short)Math.Clamp(policy.InitialPlayerMaxHp - summary.PlayerMaxHp, short.MinValue, short.MaxValue),
            OutstandingStolen = (short)Math.Clamp(summary.OutstandingStolen, 0, short.MaxValue),
            GrowthHpCredit = summary.GrowthHpCredit,
            PotionInventoryCreditHp = summary.PotionInventoryCreditHp,
            RelicHpCredit = summary.RelicHpCredit,
            RelicHealingHpCredit = summary.RelicHealingHpCredit,
            RelicSatisfiedMask = summary.RelicSatisfiedMask,
            RelicDistance = summary.RelicDistance,
            RelicSatisfiedPriority = summary.RelicSatisfiedPriority,
            FeedCount = summary.FeedCount,
            CardPlayTargetProgress = summary.CardPlayTargetProgress,
            CardPlayTargetSum = summary.CardPlayTargetSum,
            AllCardPlayTargetsSatisfied = summary.AllCardPlayTargetsSatisfied,
            CardPlayTargetsActive = policy.HasCardPlayTargets,
            PotionStrategicCost = parent.PotionStrategicCost,
            DeathSaveHpRestored = (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
            PotionMask = (ushort)(parent.PotionMask | extraPotionMask),
            ActionCount = (ushort)Math.Min(ushort.MaxValue, parent.ActionCount + Math.Max(1, promotedCount)),
            GrowthRewardCount = (ushort)Math.Clamp(summary.GrowthRewardCount, 0, ushort.MaxValue),
            Flags = flags,
            PotionCount = (byte)Math.Min(byte.MaxValue, parent.PotionCount + extraExplicitPotions),
            ExplicitPotionCount = (byte)Math.Min(byte.MaxValue, parent.ExplicitPotionCount + extraExplicitPotions),
            OptionalPaidPotionCount = parent.OptionalPaidPotionCount,
            AmbergrisCount = parent.AmbergrisCount,
            AlchemizeCount = summary.AlchemizeCount,
            EmptyPotionSlots = summary.EmptyPotionSlots,
            Turn = (byte)Math.Clamp(summary.Turn, 0, byte.MaxValue),
            DeathSaveUseCount = summary.DeathSaveUseCount,
            Outcome = HotCombatOutcome.Victory,
        };
        return HotRouteQuality.Capture(in optimistic, in policy);
    }

    /// <summary>
    /// Strict total-order pilot outcome rank aligned 1:1 with <see cref="HotRouteQuality.Compare"/>
    /// (exact <c>DeathSaveUseCount</c> BEFORE <c>TheftLoss</c>) and with non-overlapping rollout score bands.
    /// On ordinary / <see cref="SolverTheftPolicy.LetEscape"/> fights, preserves original priority where any
    /// confirmed victory outranks an unconfirmed ongoing pilot; under <see cref="SolverTheftPolicy.PreserveResources"/>,
    /// keeps Escape Victory (0 DS) strictly below Ongoing Clean so chase lines are never crushed by escape wins.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort GetPilotOutcomeRank(
        bool preserveTheft,
        bool isVictory,
        bool isDefeat,
        bool isEventDefeat,
        byte deathSaveUseCount,
        bool theftLost,
        bool ongoingIrrecoverableTheft)
        => HotOutcomeRank.Get(isVictory, isDefeat, isEventDefeat, deathSaveUseCount,
            preserveTheft && (isVictory ? theftLost : ongoingIrrecoverableTheft));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBetterVictory(
        bool preserveTheft,
        byte deathSavesB,
        int stolenB,
        bool forfeitsB,
        long vCentiB,
        int goalCreditB,
        int goalCountB,
        int turnB,
        long scoreB,
        byte deathSavesA,
        int stolenA,
        bool forfeitsA,
        long vCentiA,
        int goalCreditA,
        int goalCountA,
        int turnA,
        long scoreA)
    {
        if (deathSavesB != deathSavesA)
            return deathSavesB < deathSavesA;
        if (preserveTheft)
        {
            if (stolenB != stolenA)
                return stolenB < stolenA;
            if (forfeitsB != forfeitsA)
                return !forfeitsB;
        }
        if (vCentiB != vCentiA)
            return vCentiB > vCentiA;
        if (goalCreditB != goalCreditA)
            return goalCreditB > goalCreditA;
        if (goalCountB != goalCountA)
            return goalCountB > goalCountA;
        if (turnB != turnA)
            return turnB < turnA;
        return scoreB > scoreA;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanPromotePotionFreeSuffix(in HotSearchNode parent, in HotSearchPolicy policy)
    {
        if (policy.ForcedPotionSlotMask != 0
            && (parent.PotionMask & policy.ForcedPotionSlotMask) != policy.ForcedPotionSlotMask)
        {
            return false;
        }
        if (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
            && parent.ExplicitPotionCount < policy.MinimumRequiredPotionUses)
        {
            return false;
        }
        if (policy.EffectivePotionPolicy == SolverPotionPolicy.Disabled
            && (parent.OptionalPaidPotionCount > 0 || parent.ExplicitPotionCount > policy.ForcedDirectiveCount))
        {
            return false;
        }
        return true;
    }

    private static bool HasSetupFirstRelevantCards(
        in CombatHotState s,
        HotRules rules,
        in HotEvalLookup evalLookup)
    {
        const HotCardRoleFlags setupRelevantRoles = HotCardRoleFlags.HasSelfBuff
            | HotCardRoleFlags.HasEngineOp
            | HotCardRoleFlags.HasDraw
            | HotCardRoleFlags.HasEnemyDebuff
            | HotCardRoleFlags.AppliesWeak
            | HotCardRoleFlags.UpgradesHand;

        HotCardRoleFlags[]? cardRoles = evalLookup.CardRoles;
        HotRolloutCardMeta[]? cardMeta = evalLookup.RolloutCardMeta;
        int liveLimit = Math.Min(s.DiscardStart + s.DiscardCount, s.TotalCardCount);
        for (int idx = 0; idx < liveLimit; idx++)
        {
            ref readonly HotCard c = ref s.Cards[idx];
            if (c.CardDefId == 0 || c.CardDefId >= rules.Cards.Length)
                continue;
            HotCardDef d = rules.Cards[c.CardDefId];
            if (d.Type is CardType.Status or CardType.Curse)
                continue;
            if (d.Type == CardType.Power || d.SetupWeight > 0)
                return true;
            if (HotCombatEngine.HasEffectiveRetainKeyword(in s, in c, rules)
                || (c.Flags & HotCardFlags.SingleTurnRetain) != 0)
            {
                return true;
            }
            if (cardRoles != null && (uint)c.CardDefId < (uint)cardRoles.Length
                && (cardRoles[c.CardDefId] & setupRelevantRoles) != 0)
            {
                return true;
            }
            if (cardMeta != null && (uint)c.CardDefId < (uint)cardMeta.Length
                && (cardMeta[c.CardDefId].Flags & HotRolloutCardMetaFlags.HasSetupRelevantOp) != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static int GetHighHpSteamPhase0EffectiveHp(
        in CombatHotState s,
        in HotSearchPolicy policy,
        in HotEvalLookup lookup)
    {
        if (policy.WaterfallGiantDefId == 0)
            return 0;

        int rosterCount = s.RosterCount;
        for (int r = 0; r < rosterCount; r++)
        {
            byte eSlot = s.ActiveEnemyRoster[r];
            ref readonly HotEnemy enemy = ref s.Enemies[eSlot];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0
                || enemy.SteamPhase != 0
                || enemy.MonsterDefId != policy.WaterfallGiantDefId)
            {
                continue;
            }

            int progressHp = HotRouteQuality.EnemyHpForProgress(in enemy, policy.WaterfallGiantDefId);
            if (progressHp <= 80)
                return 0;

            byte ownerSlot = (byte)(3 + eSlot);
            int poison = 0;
            int doom = 0;
            int powerCount = s.PowerCount;
            for (int p = 0; p < powerCount; p++)
            {
                ref readonly HotPower pw = ref s.Powers[p];
                if (pw.OwnerSlot != ownerSlot || pw.Amount <= 0)
                    continue;
                if (pw.PowerDefId == lookup.PoisonDefId)
                    poison += pw.Amount;
                else if (pw.PowerDefId == lookup.DoomDefId)
                    doom += pw.Amount;
            }
            return Math.Max(0, progressHp - poison * 2 - doom);
        }
        return 0;
    }

    private static bool RunPilotFromBase(
        HotRolloutWorkspace ws,
        in HotSearchNode parent,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int horizonTurns,
        RolloutPilotKind pilot,
        bool recordTrace,
        HotRolloutTraceStep[] traceSteps,
        HotChoiceSelection[] traceChoices,
        out long finalScore,
        out bool isRealVictory,
        out bool isDefeat,
        out bool isEventDefeat,
        out byte deathSaveUseCount,
        out int outstandingStolen,
        out bool forfeitsGold,
        out bool theftLost,
        out bool ongoingIrrecoverableTheft,
        out long victoryVCenti,
        out int strategyGoalHpCredit,
        out int strategyGoalCount,
        out int endTurn,
        out int traceStepCount,
        out int stepsExecuted,
        out bool isCleanPerfectVictory,
        out HotFastSummary outSummary,
        out bool isOngoingClean,
        out long ongoingBaseScore,
        int maxTotalSteps = MaxTotalRolloutSteps,
        bool relaxRunEndingOngoingHp = false)
    {
        CombatHotState.CopyLiveFrom(in ws.BaseState, ref ws.RolloutState);
        HotColdSidecar? cold = parent.Cold;

        stepsExecuted = 0;
        traceStepCount = 0;
        isCleanPerfectVictory = false;
        outSummary = default;
        isOngoingClean = false;
        ongoingBaseScore = 0;
        int traceChoiceCount = 0;
        bool traceOverflowed = false;

        try
        {
            for (int t = 0; t < horizonTurns; t++)
            {
                if (ws.RolloutState.TerminalOutcome != HotCombatOutcome.Ongoing
                    || !HotCombatEngine.IsInProgress(in ws.RolloutState))
                {
                    break;
                }
                if (stepsExecuted >= maxTotalSteps)
                    break;

                bool turnEnded = PlaySinglePilotTurn(
                    ref ws.RolloutState,
                    ref cold,
                    ref ws.PreStepState,
                    ws.Scratch,
                    ws.ActionBuf,
                    ws.ChoiceOptBuf,
                    ws.StepChoiceBuf,
                    rules,
                    in policy,
                    in evalLookup,
                    pilot,
                    recordTrace: recordTrace && !traceOverflowed,
                    traceSteps: traceSteps,
                    traceChoices: traceChoices,
                    ref stepsExecuted,
                    out int nextTraceSteps,
                    out int nextTraceChoices,
                    traceStepOffset: traceStepCount,
                    traceChoiceOffset: traceChoiceCount,
                    maxTotalSteps: maxTotalSteps,
                    aggressiveSteamRace: evalMode is HotEvalMode.Offense or HotEvalMode.DesperateRescue);

                if (nextTraceSteps < 0)
                {
                    traceOverflowed = true;
                }
                else
                {
                    traceStepCount = nextTraceSteps;
                    traceChoiceCount = nextTraceChoices;
                }

                if (!turnEnded)
                    break;
            }
        }
        catch (HotCapacityExceededException)
        {
            ws.WaveCapacityDrops++;
            finalScore = 0;
            isRealVictory = false;
            isDefeat = false;
            isEventDefeat = false;
            deathSaveUseCount = 0;
            outstandingStolen = 0;
            forfeitsGold = false;
            theftLost = false;
            ongoingIrrecoverableTheft = false;
            victoryVCenti = 0;
            strategyGoalHpCredit = 0;
            strategyGoalCount = 0;
            endTurn = 0;
            traceStepCount = 0;
            return false;
        }

        HotFastSummary summary = HotEvaluator.ExtractStage1(in ws.RolloutState, in policy);
        outSummary = summary;
        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            parent.PotionStrategicCost,
            parent.OptionalPaidPotionCount,
            in policy);

        // Strict Victory gate (#287): NEVER treat EventDefeat / BattlewornDummyTimedOut as Victory!
        isRealVictory = summary.IsVictory
            && ws.RolloutState.TerminalOutcome == HotCombatOutcome.Victory
            && (ws.RolloutState.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) == 0
            && (!policy.HasCardPlayTargets || summary.AllCardPlayTargetsSatisfied);
        isDefeat = !isRealVictory && summary.IsDefeat;
        isEventDefeat = !isRealVictory && !isDefeat && summary.IsEventDefeat;
        deathSaveUseCount = summary.DeathSaveUseCount;
        outstandingStolen = summary.OutstandingStolen;
        forfeitsGold = summary.ForfeitsGold;
        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        theftLost = preserveTheft
            && (summary.OutstandingStolen > 0 || summary.ForfeitsGold);
        ongoingIrrecoverableTheft = false;
        victoryVCenti = 0;
        strategyGoalHpCredit = summary.StrategyGoalHpCredit;
        strategyGoalCount = summary.StrategyGoalCount;
        endTurn = ws.RolloutState.PlayerTurnNumber;

        // Mathematically non-overlapping Int64 rollout score bands across ALL outcome tiers
        // (respecting exact DeathSaveUseCount 1..100 BEFORE TheftLoss, matching HotRouteQuality.Compare
        // & GetPilotOutcomeRank; every adjacent tier gap is >= 20M so 0.65 * 20M = 13M > 10.5M max
        // static swing from EffectiveTurnBoundaryScore's [-15M, +15M] clamp):
        //   0-DS Clean Victory (Full / no-strategy):           [+5_300M, +5_400M]
        //   0-DS Clean Victory (Partial strategy progress):    [+5_100M, +5_200M]
        //   Death-save victory: continuous value around -250M inside its explicit outcome rank.
        //   0-DS Clean Victory (0-progress strategy, EV-04):   [+200k, +1.5M] (below healthy ongoing farming)
        //   0-DS Ongoing Clean (!escaped):                     [ -50M, +100M]
        //   0-DS Escape Victory (PreserveResources):           [-150M, -100M]
        //   0-DS Ongoing Escaped (PreserveResources):          [-200M, -180M]
        //   DS > 0 PreserveResources & Ongoing DS (ds=1..100): dsBase = -250M - (ds-1)*160M, ±10M per sub-band
        //     WinDS(ds, clean):     dsBase         | OngoingDS(ds, clean): dsBase - 40M
        //     WinDS(ds, theft):     dsBase - 80M   | OngoingDS(ds, theft): dsBase - 120M
        //     Lowest at ds = 100:   -16_220M
        //   EventDefeat:                                       [-18_100M, -18_000M]
        //   Defeat (player died):                              [-18_300M, -18_200M]
        if (isRealVictory)
        {
            int postCombatHeal = HotRouteQuality.RankedPostCombatRelicHeal(
                policy.PostCombatRelicHeal,
                completeVictory: true,
                summary.PlayerHp,
                summary.PlayerMaxHp);
            int netPersistentHpDeltaCenti = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                endPlayerHp: summary.PlayerHp,
                postCombatMonotoneHeal: postCombatHeal,
                initialPlayerHp: policy.InitialPlayerHp,
                endPlayerMaxHp: summary.PlayerMaxHp,
                initialPlayerMaxHp: policy.InitialPlayerMaxHp,
                deathSaveHpRestored: summary.DeathSaveHpRestored,
                growthHpCredit: policy.EconomicGrowthHp(summary.GrowthHpCredit, summary.AlchemizeCount),
                deathSaveUseCount: summary.DeathSaveUseCount,
                potionInventoryCreditHp: summary.PotionInventoryCreditHp,
                bossHpRelief: policy.StrategicBossHpRelief,
                ignoreLongTermRewards: policy.IgnoreLongTermRewards,
                relicHpCredit: summary.RelicHpCredit,
                relicHealingHpCredit: summary.RelicHealingHpCredit,
                feedMaxHpExcluded: summary.FeedCount * policy.FeedMaxHpPerKill);
            victoryVCenti = (long)netPersistentHpDeltaCenti - netPotionCostCenti;

            if (summary.DeathSaveUseCount > 0)
            {
                finalScore = -250_000_000L + Math.Clamp(
                    victoryVCenti * 390L
                    + (long)summary.StrategyGoalCount * 25_000L
                    - Math.Min((long)summary.OutstandingStolen, 1_000L) * 1_000L
                    - (summary.ForfeitsGold ? 200_000L : 0L)
                    - (long)ws.RolloutState.PlayerTurnNumber * 5_000L,
                    -10_000_000L, 10_000_000L);
            }
            else if (theftLost)
            {
                // PreserveResources (0 death saves): keep escape-with-loot wins strictly below ongoing
                // recoverable fight states ([-50M, +100M]) and strictly above Death-Save wins and Defeats.
                long rawEscapeWin = -125_000_000L
                    + victoryVCenti * 390L
                    - Math.Min((long)summary.OutstandingStolen, 1_000L) * 1_000L
                    - (summary.ForfeitsGold ? 200_000L : 0L)
                    - (long)ws.RolloutState.PlayerTurnNumber * 5_000L;
                finalScore = Math.Clamp(rawEscapeWin, -150_000_000L, -100_000_000L);
            }
            else if (!policy.HasAnyStrategyTargets || summary.AllStrategyTargetsSatisfied)
            {
                long rawWin = 5_350_000_000L
                    + victoryVCenti * 390L
                    + (policy.HasAnyStrategyTargets ? (long)summary.StrategyGoalCount * 25_000L : 0L)
                    - (long)ws.RolloutState.PlayerTurnNumber * 5_000L;
                finalScore = Math.Clamp(rawWin, 5_300_000_000L, 5_400_000_000L);
            }
            else if (summary.StrategyGoalCount > 0 || summary.StrategyGoalHpCredit > 0)
            {
                long rawWin = 5_150_000_000L
                    + victoryVCenti * 390L
                    + (long)summary.StrategyGoalCount * 25_000L
                    - (long)ws.RolloutState.PlayerTurnNumber * 5_000L;
                finalScore = Math.Clamp(rawWin, 5_100_000_000L, 5_200_000_000L);
            }
            else
            {
                // EV-04: keep 0-progress unsatisfied strategy-mode rollout wins well below healthy
                // ongoing farming states so stalling/farming lines aren't crushed at turn boundaries.
                long rawWin = 800_000L
                    + victoryVCenti * 390L
                    - (long)ws.RolloutState.PlayerTurnNumber * 5_000L;
                finalScore = Math.Clamp(rawWin, 200_000L, 1_500_000L);
            }
        }
        else if (isDefeat || isEventDefeat)
        {
            if (isEventDefeat)
            {
                long rawEventDefeat = -18_050_000_000L
                    + (long)Math.Min((int)ws.RolloutState.PlayerTurnNumber, 30) * 60_000L
                    - (long)Math.Min(summary.EnemyHpSum, 2000) * 10_000L;
                finalScore = Math.Clamp(rawEventDefeat, -18_100_000_000L, -18_000_000_000L);
            }
            else
            {
                bool hasUnusedPaidPotions = policy.EffectivePotionPolicy != SolverPotionPolicy.Disabled
                    && policy.PaidOptionalPotionCount > 0
                    && (policy.PaidOptionalSlotMask & ~parent.PotionMask) != 0;
                long defeatBase = (evalMode == HotEvalMode.DesperateRescue || hasUnusedPaidPotions)
                    ? -18_230_000_000L
                    : -18_250_000_000L;
                long rawDefeat = defeatBase
                    + (long)Math.Min((int)ws.RolloutState.PlayerTurnNumber, 30) * 60_000L
                    - (long)Math.Min(summary.EnemyHpSum, 2000) * 10_000L;
                finalScore = Math.Clamp(rawDefeat, -18_300_000_000L, -18_200_000_000L);
            }
        }
        else
        {
            HotEvaluator.EvaluateState(
                in ws.RolloutState,
                cold,
                rules,
                in policy,
                in evalLookup,
                in summary,
                netPotionCostCenti,
                parent.ActionCount + stepsExecuted,
                evalMode,
                out HotEvalFeatures features,
                relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);
            ongoingIrrecoverableTheft = preserveTheft && features.HasTheftEscaped;
            if (summary.DeathSaveUseCount == 0 && !ongoingIrrecoverableTheft)
            {
                isOngoingClean = true;
                ongoingBaseScore = features.Score
                    + (long)netPotionCostCenti * HotEvaluator.GetOngoingPotionWeightPerCenti(evalMode)
                    + (long)parent.ActionCount * 5L;
                finalScore = Math.Clamp(features.Score, -50_000_000L, 100_000_000L);
            }
            else
            {
                long degradedOffset = Math.Clamp(
                    (long)(summary.PlayerHp - summary.DeathSaveHpRestored - policy.InitialPlayerHp) * 39_000L
                    - (long)summary.EnemyHpSum * 10_000L
                    - (long)netPotionCostCenti * 390L,
                    -10_000_000L,
                    10_000_000L);
                if (summary.DeathSaveUseCount == 0)
                {
                    finalScore = -190_000_000L + degradedOffset;
                }
                else
                {
                    int ds = Math.Min((int)summary.DeathSaveUseCount, 100);
                    long dsBase = -250_000_000L - (long)(ds - 1) * 160_000_000L;
                    finalScore = (!ongoingIrrecoverableTheft ? (dsBase - 40_000_000L) : (dsBase - 120_000_000L))
                        + degradedOffset;
                }
            }
        }

        if (!isRealVictory || traceOverflowed || traceStepCount <= 0)
            traceStepCount = 0;

        isCleanPerfectVictory = isRealVictory
            && !theftLost
            && summary.DeathSaveUseCount == 0
            && summary.HpLost == 0
            && summary.PlayerHp >= policy.InitialPlayerMaxHp
            && !policy.HasAnyHealOrUnknownGeneration
            && !policy.HasAlchemizeInDeck
            && !policy.HasPotentialGrowthUpside
            && (!policy.HasAnyStrategyTargets || summary.AllStrategyTargetsSatisfied)
            && (!recordTrace || traceStepCount > 0);

        return true;
    }

    private static bool PlaySinglePilotTurn(
        ref CombatHotState state,
        ref HotColdSidecar? cold,
        ref CombatHotState preStepState,
        HotExecScratch scratch,
        HotAction[] actionBuf,
        HotChoiceSelection[] choiceOptBuf,
        Span<HotChoiceSelection> stepChoices,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        RolloutPilotKind pilot,
        bool recordTrace,
        HotRolloutTraceStep[]? traceSteps,
        HotChoiceSelection[]? traceChoices,
        ref int totalStepsExecuted,
        out int outTraceSteps,
        out int outTraceChoices,
        int traceStepOffset,
        int traceChoiceOffset,
        int maxTotalSteps = MaxTotalRolloutSteps,
        bool aggressiveSteamRace = false)
    {
        outTraceSteps = traceStepOffset;
        outTraceChoices = traceChoiceOffset;

        int actionsThisTurn = 0;
        int startTurn = state.PlayerTurnNumber;

        Span<ulong> blockedActionBits = stackalloc ulong[4]; // covers up to 256 legal actions
        Span<int> handEnergyCosts = stackalloc int[32];
        Span<int> handStarCosts = stackalloc int[32];
        Span<int> enemyHp = stackalloc int[HotLimits.MaxEnemies];
        Span<int> enemyBlock = stackalloc int[HotLimits.MaxEnemies];
        Span<int> enemyIncoming = stackalloc int[HotLimits.MaxEnemies];
        Span<byte> enemyVuln = stackalloc byte[HotLimits.MaxEnemies];

        while (totalStepsExecuted < maxTotalSteps)
        {
            if (state.TerminalOutcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in state))
                return false;

            // RO-02: Lazy canonicalization — cards already carry unique non-zero deterministic UIDs
            // from base-state initialization, so only re-canonicalize here on extreme UID growth,
            // and lazily inside ExecuteActionWithGreedyChoices when res.NeedsChoice actually triggers.
            if (state.NextCardUid >= 60_000)
            {
                HotStatePacker.CanonicalizeForPack(ref state, ref cold);
                HotParallelExpander.AssignDeterministicCardUids(ref state);
            }

            int actionCount = HotCombatEngine.EnumerateLegalActionsWithCosts(
                in state,
                cold,
                rules,
                actionBuf,
                handEnergyCosts,
                handStarCosts,
                policy.NeverPlayCardDefIds,
                includePotions: false);

            if (actionCount <= 0)
                return false;

            // Fast path when only EndTurn is legal (or action cap forces EndTurn): skip ComputeFastTurnContext
            // and SelectBestPilotAction (~20-25% of all rollout steps), falling back lazily only if NeedsChoice fires.
            if (actionCount == 1 && actionBuf[0].Kind == HotActionKind.EndTurn)
            {
                HotAction endAct = actionBuf[0];
                CombatHotState.CopyLiveFrom(in state, ref preStepState);
                HotColdSidecar? preEndCold = cold;
                HotStepResult endRes = HotCombatEngine.Step(ref state, ref cold, rules, scratch, endAct, default);
                if (!endRes.Executed)
                {
                    CombatHotState.CopyLiveFrom(in preStepState, ref state);
                    cold = preEndCold;
                    return false;
                }
                if (!endRes.NeedsChoice)
                {
                    if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                        && !policy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                    {
                        CombatHotState.CopyLiveFrom(in preStepState, ref state);
                        cold = preEndCold;
                        return false;
                    }
                    totalStepsExecuted++;
                    actionsThisTurn++;
                    if (recordTrace && traceSteps != null && traceChoices != null)
                    {
                        if (outTraceSteps < 0 || outTraceSteps >= traceSteps.Length)
                            outTraceSteps = -1;
                        else
                        {
                            traceSteps[outTraceSteps++] = new HotRolloutTraceStep
                            {
                                Action = endAct,
                                CardUid = 0,
                                CardDefId = 0,
                                TargetCombatId = 0,
                                ChoiceCount = 0,
                                ChoiceOffset = -1,
                            };
                        }
                    }
                    if (state.TerminalOutcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in state))
                        return false;
                    return true;
                }
                // EndTurn triggered a choice (e.g. Retain / ToolsOfTheTrade): restore and take normal path.
                CombatHotState.CopyLiveFrom(in preStepState, ref state);
                cold = preEndCold;
            }

            ComputeFastTurnContext(
                in state,
                rules,
                in evalLookup,
                enemyHp,
                enemyBlock,
                enemyIncoming,
                enemyVuln,
                out FastTurnContext ctx);

            blockedActionBits.Clear();
            if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue)
            {
                int maxCheck = Math.Min(actionCount, 256);
                for (int a = 0; a < maxCheck; a++)
                {
                    HotAction act = actionBuf[a];
                    if (act.Kind != HotActionKind.PlayCard || act.SlotOrHandIdx >= state.HandCount)
                        continue;
                    ref readonly HotCard c = ref state.Cards[act.SlotOrHandIdx];
                    if (c.CardDefId < rules.Cards.Length
                        && rules.Cards[c.CardDefId].CardId == HotCustomCardId.BrightestFlame)
                    {
                        int flameCost = HotCombatEngine.GetNamedVarInt(in c, rules.Cards[c.CardDefId], "MaxHp", 2);
                        if (!policy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent + flameCost))
                            blockedActionBits[a >> 6] |= 1UL << (a & 63);
                    }
                }
            }

            bool stepSucceeded = false;

            while (true)
            {
                int chosenIdx;
                if (actionsThisTurn >= MaxActionsPerRolloutTurn)
                {
                    chosenIdx = FindUnblockedEndTurnIndex(actionBuf, actionCount, blockedActionBits);
                }
                else
                {
                    chosenIdx = SelectBestPilotAction(
                        in state,
                        cold,
                        rules,
                        in policy,
                        in evalLookup,
                        actionBuf,
                        actionCount,
                        handEnergyCosts,
                        handStarCosts,
                        blockedActionBits,
                        in ctx,
                        enemyHp,
                        enemyBlock,
                        enemyIncoming,
                        enemyVuln,
                        pilot,
                        aggressiveSteamRace);
                }

                if (chosenIdx < 0)
                    return false;

                HotAction chosenAction = actionBuf[chosenIdx];
                ushort cardUid = 0;
                ushort cardDefId = 0;
                uint targetCombatId = 0;
                if (recordTrace && policy.HasForcedDirectives && chosenAction.Kind == HotActionKind.PlayCard)
                {
                    HotParallelExpander.AssignDeterministicCardUids(ref state);
                    ref readonly HotCard chosenCard = ref state.Cards[chosenAction.SlotOrHandIdx];
                    cardUid = chosenCard.CardUid;
                    cardDefId = chosenCard.CardDefId;
                    if (chosenAction.TargetEnemySlot >= 0)
                        targetCombatId = state.Enemies[chosenAction.TargetEnemySlot].Vital.CombatId;
                }
                bool skipPreStepCopy = CanSkipPreStepCopy(in state, chosenAction, rules, in evalLookup, in ctx);

                int choiceCount = 0;
                bool resolved;
                HotColdSidecar? preStepCold = null;

                if (skipPreStepCopy)
                {
                    // RO-02: Pure bytecode non-choice card with no StratagemPower cannot trigger NeedsChoice;
                    // execute directly without copying the full CombatHotState into preStepState.
                    HotStepResult fastRes = HotCombatEngine.Step(
                        ref state,
                        ref cold,
                        rules,
                        scratch,
                        chosenAction,
                        default);
                    resolved = fastRes.Executed && !fastRes.NeedsChoice;
                }
                else
                {
                    CombatHotState.CopyLiveFrom(in state, ref preStepState);
                    preStepCold = cold;

                    resolved = ExecuteActionWithGreedyChoices(
                        ref state,
                        ref cold,
                        ref preStepState,
                        ref preStepCold,
                        rules,
                        in evalLookup,
                        scratch,
                        chosenAction,
                        ctx.UnblockedIncoming,
                        ctx.HasRetainHand,
                        ctx.MinSandpitTurns < int.MaxValue,
                        choiceOptBuf,
                        stepChoices,
                        policy.NeverPlayCardDefIds,
                        out choiceCount);
                }

                if (resolved
                    && policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                    && !policy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                {
                    resolved = false;
                }

                if (resolved)
                {
                    totalStepsExecuted++;
                    actionsThisTurn++;

                    if (recordTrace && traceSteps != null && traceChoices != null)
                    {
                        if (outTraceSteps < 0
                            || outTraceSteps >= traceSteps.Length
                            || outTraceChoices + choiceCount > traceChoices.Length)
                        {
                            outTraceSteps = -1;
                        }
                        else
                        {
                            int savedChoiceOffset = -1;
                            if (choiceCount > 0)
                            {
                                savedChoiceOffset = outTraceChoices;
                                stepChoices[..choiceCount].CopyTo(traceChoices.AsSpan(savedChoiceOffset, choiceCount));
                                outTraceChoices += choiceCount;
                            }
                            traceSteps[outTraceSteps++] = new HotRolloutTraceStep
                            {
                                Action = chosenAction,
                                CardUid = cardUid,
                                CardDefId = cardDefId,
                                TargetCombatId = targetCombatId,
                                ChoiceCount = (byte)choiceCount,
                                ChoiceOffset = savedChoiceOffset,
                            };
                        }
                    }

                    stepSucceeded = true;

                    if (state.TerminalOutcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in state))
                        return false;

                    if (chosenAction.Kind == HotActionKind.EndTurn || state.PlayerTurnNumber > startTurn)
                        return true;

                    break;
                }

                // If a fast-path step ever unexpectedly failed without a pre-step snapshot, abort cleanly.
                if (skipPreStepCopy)
                    return false;

                // Failed to execute or resolve choices: restore pre-step state and block this action index.
                CombatHotState.CopyLiveFrom(in preStepState, ref state);
                cold = preStepCold;
                if ((uint)chosenIdx < 256u)
                    blockedActionBits[chosenIdx >> 6] |= 1UL << (chosenIdx & 63);
                else
                    return false;

                if (chosenAction.Kind == HotActionKind.EndTurn)
                    return false;
            }

            if (!stepSucceeded)
                return false;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanSkipPreStepCopy(
        in CombatHotState s,
        HotAction action,
        HotRules rules,
        in HotEvalLookup evalLookup,
        in FastTurnContext ctx)
    {
        if (action.Kind != HotActionKind.PlayCard || action.SlotOrHandIdx >= s.HandCount || ctx.HasStratagemPower)
            return false;
        ushort cardDefId = s.Cards[action.SlotOrHandIdx].CardDefId;
        HotRolloutCardMeta[]? meta = evalLookup.RolloutCardMeta;
        if (meta != null && (uint)cardDefId < (uint)meta.Length)
            return (meta[cardDefId].Flags & HotRolloutCardMetaFlags.CanSkipPreStepCopyBase) != 0;
        if (cardDefId == 0 || cardDefId >= rules.Cards.Length)
            return false;
        HotCardDef def = rules.Cards[cardDefId];
        if (def.OpCount == 0
            || def.CustomHandlerId != 0
            || def.CanGenerateUnknown
            || def.CardId == HotCustomCardId.BrightestFlame)
        {
            return false;
        }
        ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps(def.DefId);
        for (int k = 0; k < ops.Length; k++)
        {
            HotCardOpKind op = ops[k].Op;
            if (op == HotCardOpKind.Custom || op == HotCardOpKind.DiscardHand)
                return false;
        }
        return true;
    }

    private static bool ExecuteActionWithGreedyChoices(
        ref CombatHotState state,
        ref HotColdSidecar? cold,
        ref CombatHotState preStepState,
        ref HotColdSidecar? preStepCold,
        HotRules rules,
        in HotEvalLookup evalLookup,
        HotExecScratch scratch,
        HotAction action,
        int unblockedIncoming,
        bool hasRetainHand,
        bool hasActiveSandpit,
        HotChoiceSelection[] choiceOptBuf,
        Span<HotChoiceSelection> stepChoices,
        ReadOnlySpan<ushort> blockedAutoPlayCardDefIds,
        out int choiceCount)
    {
        choiceCount = 0;

        HotStepResult res = HotCombatEngine.Step(ref state, ref cold, rules, scratch, action, default);
        if (!res.Executed)
            return false;

        if (res.NeedsChoice)
        {
            // RO-02: Lazily canonicalize + assign deterministic CardUids on the pre-step snapshot
            // right before choice enumeration/picking so UID tie-breaks (DOP=1 == DOP=N) and
            // recorded HotChoiceSelection UIDs match TryPromoteRolloutVictory / HotPlanMaterializer
            // bit-for-bit without paying canonicalization on non-choice steps.
            CombatHotState.CopyLiveFrom(in preStepState, ref state);
            cold = preStepCold;
            HotStatePacker.CanonicalizeForPack(ref state, ref cold);
            HotParallelExpander.AssignDeterministicCardUids(ref state);
            CombatHotState.CopyLiveFrom(in state, ref preStepState);
            preStepCold = cold;

            res = HotCombatEngine.Step(ref state, ref cold, rules, scratch, action, default);
            if (!res.Executed)
                return false;
        }

        while (res.NeedsChoice)
        {
            if (choiceCount >= stepChoices.Length || choiceCount >= HotLimits.MaxChoicesPerAction)
                return false;

            int optCount = HotCombatEngine.EnumerateChoiceOptions(
                in state,
                cold,
                rules,
                scratch,
                choiceOptBuf,
                blockedAutoPlayCardDefIds);

            int choiceUnblockedIncoming = state.PlayerTurnNumber != preStepState.PlayerTurnNumber
                ? 0
                : unblockedIncoming;

            if (!TryPickDeterministicGreedyChoice(
                    in state,
                    cold,
                    rules,
                    in evalLookup,
                    scratch.PendingChoiceKind,
                    scratch.PendingChoiceIntent,
                    scratch.PendingChoiceSourceCardDefId,
                    scratch.PendingChoiceMin,
                    scratch.PendingChoiceMax,
                    choiceUnblockedIncoming,
                    hasRetainHand,
                    hasActiveSandpit,
                    choiceOptBuf,
                    optCount,
                    stepChoices[..choiceCount],
                    out HotChoiceSelection picked))
            {
                return false;
            }

            stepChoices[choiceCount++] = picked;

            CombatHotState.CopyLiveFrom(in preStepState, ref state);
            cold = preStepCold;
            res = HotCombatEngine.Step(
                ref state,
                ref cold,
                rules,
                scratch,
                action,
                stepChoices[..choiceCount]);

            if (!res.Executed)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Fast, zero-allocation, 100% domain-agnostic deterministic choice picker inside rollouts.
    /// Uses explicit <see cref="HotChoiceIntent"/> to separate Discard, Exhaust, PutOnDrawTop,
    /// Discount, Transform, and beneficial prompts while preserving full legal reachability.
    /// </summary>
    internal static bool TryPickDeterministicGreedyChoice(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        in HotEvalLookup evalLookup,
        HotChoiceKind pendingKind,
        HotChoiceIntent pendingIntent,
        ushort sourceCardDefId,
        byte minCount,
        byte maxCount,
        int unblockedIncoming,
        bool hasRetainHand,
        bool hasActiveSandpit,
        HotChoiceSelection[] optBuf,
        int optCount,
        ReadOnlySpan<HotChoiceSelection> alreadyPicked,
        out HotChoiceSelection picked)
    {
        picked = default;
        if (optCount <= 0)
        {
            if (minCount == 0)
            {
                picked = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
                return true;
            }
            return false;
        }

        bool hasNoneOption = minCount == 0;
        for (int i = 0; i < optCount; i++)
        {
            if (optBuf[i].Kind == HotChoiceKind.None)
            {
                hasNoneOption = true;
                break;
            }
        }

        // Classify choice direction via explicit HotChoiceIntent first, falling back to source metadata
        // only when pendingIntent == HotChoiceIntent.Unknown.
        // Note: HandCard + PutOnDrawTop (ThinkingAhead/Glimmer/PhotonCut) keeps preferLowestQuality=true
        // with specialized scoring (unaffordable good cards lowest -> safe basics -> core playable cards ->
        // curses/statuses highest +600..+750) so rollouts never throw playable SovereignBlade/Powers/Block
        // back onto the draw pile mid-turn while still never putting curses/statuses on draw top!
        bool isUpgradePrompt = pendingIntent == HotChoiceIntent.Upgrade;
        bool isBeneficialHandChoice;
        if (pendingKind == HotChoiceKind.HandCard)
        {
            if (pendingIntent != HotChoiceIntent.Unknown)
            {
                isBeneficialHandChoice = pendingIntent is
                    HotChoiceIntent.Upgrade
                    or HotChoiceIntent.Retain
                    or HotChoiceIntent.Copy
                    or HotChoiceIntent.Discount
                    or HotChoiceIntent.MakeSly
                    or HotChoiceIntent.AutoPlay
                    or HotChoiceIntent.ToHand;
            }
            else
            {
                isBeneficialHandChoice = ShouldPreferHighestHandChoice(sourceCardDefId, rules, minCount, out isUpgradePrompt);
            }
        }
        else
        {
            isBeneficialHandChoice = false;
        }

        // Destructive DrawPile prompts (Charge, Cleanse, Seance) transform/exhaust draw-pile cards and
        // MUST pick lowest quality (Void/Curses/Statuses/Strikes) rather than best Rare/Power cards.
        bool isDestructiveDrawChoice = pendingKind == HotChoiceKind.DrawPile
            && (pendingIntent is HotChoiceIntent.Exhaust or HotChoiceIntent.Transform
                || (pendingIntent == HotChoiceIntent.Unknown && ShouldPreferLowestDrawChoice(sourceCardDefId, rules)));

        bool isGuardsHandChoice = pendingKind == HotChoiceKind.HandCard
            && sourceCardDefId != 0
            && sourceCardDefId < rules.Cards.Length
            && rules.Cards[sourceCardDefId].CardId == HotCustomCardId.Guards;

        int maxOptionalCap = Math.Min(5, HotLimits.MaxChoicesPerAction - 1);
        int optionalPickLimit = maxCount > 1 ? Math.Min((int)maxCount, maxOptionalCap) : maxOptionalCap;
        if (isGuardsHandChoice)
            optionalPickLimit = Math.Min(4, optionalPickLimit);

        if (hasNoneOption
            && alreadyPicked.Length > 0
            && !isBeneficialHandChoice
            && (pendingKind == HotChoiceKind.GeneratedCard || alreadyPicked.Length >= optionalPickLimit))
        {
            picked = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
            return true;
        }

        bool preferLowestQuality = (pendingKind == HotChoiceKind.HandCard && !isBeneficialHandChoice)
            || isDestructiveDrawChoice;

        bool isNextTurnPileChoice = isDestructiveDrawChoice
            || (pendingKind == HotChoiceKind.DiscardPile && pendingIntent == HotChoiceIntent.PutOnDrawTop)
            || (pendingKind == HotChoiceKind.DiscardPile
                && sourceCardDefId != 0
                && sourceCardDefId < rules.Cards.Length
                && rules.Cards[sourceCardDefId].CardId is HotCustomCardId.CosmicIndifference or HotCustomCardId.Headbutt or HotCustomCardId.WahKi);

        int evalUnblockedIncoming = isGuardsHandChoice ? 0 : unblockedIncoming;
        int evalAvailableEnergy = (isBeneficialHandChoice || isNextTurnPileChoice) ? -1 : s.Energy;
        bool hasPlayerHex = evalLookup.HexedAfflId != 0
            && s.ActiveHookMask != 0
            && HasPlayerPowerPositive(in s, evalLookup.HexDefId);
        bool hasImmediateExhaustPayoff = pendingKind == HotChoiceKind.HandCard
            && pendingIntent is HotChoiceIntent.Exhaust or HotChoiceIntent.CurseExhaustElseDiscard
            && HasImmediateExhaustSynergy(in s, in evalLookup, unblockedIncoming);
        bool guardsUnderThreat = isGuardsHandChoice && unblockedIncoming > 0;

        int bestIdx = -1;
        int bestQuality = preferLowestQuality ? int.MaxValue : int.MinValue;
        ushort bestUid = ushort.MaxValue;

        for (int i = 0; i < optCount; i++)
        {
            HotChoiceSelection opt = optBuf[i];
            if (opt.Kind == HotChoiceKind.None)
                continue;

            if (opt.Kind != HotChoiceKind.GeneratedCard && IsUidAlreadyPicked(alreadyPicked, opt.Kind, opt.CardUidOrIndex))
                continue;

            // Never transform SovereignBlade (especially forged blades) via optional Guards prompts.
            if (hasNoneOption
                && isGuardsHandChoice
                && opt.CardDefId < rules.Cards.Length
                && rules.Cards[opt.CardDefId].CardId == HotCustomCardId.SovereignBlade)
            {
                continue;
            }

            int q = ComputeGenericChoiceCardQuality(
                in s,
                cold,
                rules,
                evalLookup.CardRoles,
                opt,
                evalUnblockedIncoming,
                evalAvailableEnergy,
                isUpgradePrompt,
                hasRetainHand,
                pendingIntent,
                hasPlayerHex,
                evalLookup.HexedAfflId,
                hasImmediateExhaustPayoff,
                hasActiveSandpit,
                guardsUnderThreat);

            bool better;
            if (bestIdx < 0)
            {
                better = true;
            }
            else if (preferLowestQuality)
            {
                better = q < bestQuality || (q == bestQuality && opt.CardUidOrIndex < bestUid);
            }
            else
            {
                better = q > bestQuality || (q == bestQuality && opt.CardUidOrIndex < bestUid);
            }

            if (better)
            {
                bestIdx = i;
                bestQuality = q;
                bestUid = opt.CardUidOrIndex;
            }
        }

        if (bestIdx < 0)
        {
            if (hasNoneOption)
            {
                picked = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
                return true;
            }
            return false;
        }

        if (hasNoneOption && preferLowestQuality)
        {
            bool nonLethalSafe = unblockedIncoming == 0
                || (unblockedIncoming < s.Player.CurrentHp
                    && s.Player.CurrentHp - unblockedIncoming > Math.Max(4, s.Player.MaxHp / 5));
            int maxAllowedQuality;
            if (isGuardsHandChoice)
                maxAllowedQuality = unblockedIncoming > 0 ? 80 : -1;
            else if (nonLethalSafe)
                maxAllowedQuality = 75;
            else if (unblockedIncoming < s.Player.CurrentHp)
                maxAllowedQuality = 65;
            else
                maxAllowedQuality = -1;

            if (bestQuality > maxAllowedQuality)
            {
                picked = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
                return true;
            }
        }

        if (hasNoneOption && !preferLowestQuality)
        {
            if (bestQuality < 0
                || (pendingKind == HotChoiceKind.GeneratedCard && s.HandCount >= 9 && bestQuality < 250))
            {
                picked = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
                return true;
            }
        }

        picked = optBuf[bestIdx];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasPlayerPowerPositive(in CombatHotState s, ushort powerDefId)
    {
        if (powerDefId == 0)
            return false;
        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.OwnerSlot == 0 && p.PowerDefId == powerDefId && p.Amount > 0)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasImmediateExhaustSynergy(
        in CombatHotState s,
        in HotEvalLookup lookup,
        int unblockedIncoming)
    {
        if (lookup.HasCharonsAshes || lookup.HasForgottenSoul)
            return true;
        if (lookup.JossPaperStateSlot < s.RelicStateCount
            && s.RelicStates[lookup.JossPaperStateSlot].Current == 4)
        {
            return true;
        }
        if (lookup.FeelNoPainDefId == 0 && lookup.DarkEmbraceDefId == 0)
            return false;
        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.OwnerSlot != 0 || p.Amount <= 0)
                continue;
            if (p.PowerDefId == lookup.DarkEmbraceDefId)
                return true;
            if (p.PowerDefId == lookup.FeelNoPainDefId && unblockedIncoming > 0)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUidAlreadyPicked(
        ReadOnlySpan<HotChoiceSelection> alreadyPicked,
        HotChoiceKind kind,
        ushort uid)
    {
        for (int i = 0; i < alreadyPicked.Length; i++)
        {
            if (alreadyPicked[i].Kind == kind && alreadyPicked[i].CardUidOrIndex == uid)
                return true;
        }
        return false;
    }

    private static int ComputeGenericChoiceCardQuality(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        HotCardRoleFlags[]? cardRoles,
        HotChoiceSelection opt,
        int unblockedIncoming,
        int availableEnergy,
        bool isUpgradePrompt,
        bool hasRetainHand,
        HotChoiceIntent choiceIntent,
        bool hasPlayerHex,
        byte hexedAfflId,
        bool hasImmediateExhaustPayoff,
        bool hasActiveSandpit,
        bool guardsUnderThreat)
    {
        if (opt.CardDefId == 0 || opt.CardDefId >= rules.Cards.Length)
            return 0;

        HotCardDef def = rules.Cards[opt.CardDefId];
        if (opt.Kind is HotChoiceKind.HandCard or HotChoiceKind.DrawPile or HotChoiceKind.DiscardPile or HotChoiceKind.ExhaustPile)
        {
            HotPileKind pile = opt.Kind switch
            {
                HotChoiceKind.HandCard => HotPileKind.Hand,
                HotChoiceKind.DrawPile => HotPileKind.Draw,
                HotChoiceKind.DiscardPile => HotPileKind.Discard,
                _ => HotPileKind.Exhaust,
            };
            int idx = HotCombatEngine.FindCardIndexByUid(in s, pile, opt.CardUidOrIndex);
            if (idx >= 0)
            {
                return ComputeCardInstanceQuality(
                    in s,
                    in s.Cards[idx],
                    def,
                    cold,
                    rules,
                    unblockedIncoming,
                    availableEnergy,
                    isUpgradePrompt,
                    cardRoles,
                    hasRetainHand,
                    opt.Kind,
                    choiceIntent,
                    hasPlayerHex,
                    hexedAfflId,
                    hasImmediateExhaustPayoff,
                    hasActiveSandpit,
                    guardsUnderThreat);
            }
        }

        int baseQ = ComputeCardBaseQuality(def, rules);
        if (def.Type is not (CardType.Curse or CardType.Status or CardType.Quest))
        {
            int genCost = Math.Max(0, (int)def.BaseCost);
            bool affordableNow = availableEnergy < 0 || genCost <= availableEnergy;
            if (unblockedIncoming > 0 && (def.GainsBlock || def.IsDefendTag) && affordableNow)
            {
                int rawBlock = def.BaseBlock > 0 ? def.BaseBlock : 5;
                int usefulBlock = Math.Min(rawBlock, unblockedIncoming);
                bool lethal = unblockedIncoming >= s.Player.CurrentHp;
                bool heavyThreat = lethal
                    || unblockedIncoming >= 12
                    || (unblockedIncoming * 4 >= Math.Max(1, s.Player.CurrentHp));
                if (lethal)
                    baseQ += 220 + Math.Min(usefulBlock * 14, 180);
                else if (heavyThreat)
                    baseQ += 170 + Math.Min(usefulBlock * 10, 130);
                else
                    baseQ += 70 + Math.Min(usefulBlock * 8, 80);
            }
            bool isRetained = hasRetainHand || (((HotCardKeywordMask)def.BaseKeywords & HotCardKeywordMask.Retain) != 0);
            bool hasDraw = (cardRoles != null && (uint)def.DefId < (uint)cardRoles.Length
                    && (cardRoles[def.DefId] & HotCardRoleFlags.HasDraw) != 0)
                || def.CardId == HotCustomCardId.CosmicIndifference;
            if (availableEnergy >= 0 && genCost > availableEnergy && !isRetained && !hasDraw)
            {
                int prePenalty = baseQ;
                bool urgentThreat = unblockedIncoming > 0
                    && (unblockedIncoming >= s.Player.CurrentHp
                        || unblockedIncoming >= 12
                        || (unblockedIncoming * 4 >= Math.Max(1, s.Player.CurrentHp)));
                baseQ -= urgentThreat ? 25 : 15;
                int floor = (!isUpgradePrompt && prePenalty > 80) ? 85 : 10;
                if (!isUpgradePrompt && baseQ < floor)
                    baseQ = floor;
            }
        }
        return baseQ;
    }

    private static bool IsDestructiveHandChoice(HotCardDef def, HotRules rules)
    {
        if (def.CardId is
            HotCustomCardId.Acrobatics
            or HotCustomCardId.DaggerThrow
            or HotCustomCardId.HiddenDaggers
            or HotCustomCardId.Prepared
            or HotCustomCardId.Survivor
            or HotCustomCardId.Brand
            or HotCustomCardId.BurningPact
            or HotCustomCardId.TrueGrit
            or HotCustomCardId.Scavenge
            or HotCustomCardId.Purity
            or HotCustomCardId.Begone
            or HotCustomCardId.Guards
            or HotCustomCardId.Florescence
            or HotCustomCardId.TheHermit
            or HotCustomCardId.SculptingStrike)
        {
            return true;
        }

        if (def.OpCount > 0)
        {
            ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps(def.DefId);
            for (int k = 0; k < ops.Length; k++)
            {
                if (ops[k].Op == HotCardOpKind.DiscardHand)
                    return true;
            }
        }

        return false;
    }

    private static bool ShouldPreferHighestHandChoice(
        ushort sourceCardDefId,
        HotRules rules,
        byte minCount,
        out bool isUpgradePrompt)
    {
        isUpgradePrompt = false;
        if (sourceCardDefId == 0 || sourceCardDefId >= rules.Cards.Length)
            return false;

        HotCardDef def = rules.Cards[sourceCardDefId];

        switch (def.CardId)
        {
            case HotCustomCardId.Armaments:
                isUpgradePrompt = true;
                return true;
            case HotCustomCardId.Nightmare:
            case HotCustomCardId.DualWield:
            case HotCustomCardId.DecisionsDecisions:
            case HotCustomCardId.HeirloomHammer:
            case HotCustomCardId.Transfigure:
            case HotCustomCardId.HandTrick:
            case HotCustomCardId.Snap:
                return true;
        }

        if (IsDestructiveHandChoice(def, rules))
            return false;

        // Metadata-driven classification for unlisted beneficial HandCard prompts
        // (Retain, Setup, Cost-reduce, Copy, Upgrade, Forge) via HotCardDef ops/entry/vars.
        if (def.OpCount > 0)
        {
            ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps(def.DefId);
            for (int k = 0; k < ops.Length; k++)
            {
                if (ops[k].Op == HotCardOpKind.Forge)
                    return true;
            }
        }

        string entry = def.Entry;
        if (!string.IsNullOrEmpty(entry))
        {
            if (entry.Contains("UPGRADE", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("ARMAMENT", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("APOTHEOSIS", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("SMITH", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("TEMPER", StringComparison.OrdinalIgnoreCase))
            {
                isUpgradePrompt = true;
                return true;
            }
            if (entry.Contains("RETAIN", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("SETUP", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("FORETHOUGHT", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("COPY", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("DUPLICATE", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("CLONE", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("FORGE", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("ENLIGHTEN", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("DISCOUNT", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("REDUCE", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("MIRROR", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("REPEAT", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string[] varNames = def.OrderedVarNames;
        if (varNames != null)
        {
            for (int i = 0; i < varNames.Length; i++)
            {
                string? vn = varNames[i];
                if (string.IsNullOrEmpty(vn))
                    continue;
                if (vn.Contains("Upgrade", StringComparison.OrdinalIgnoreCase))
                {
                    isUpgradePrompt = true;
                    return true;
                }
                if (vn.Contains("Repeat", StringComparison.OrdinalIgnoreCase)
                    || vn.Contains("Copy", StringComparison.OrdinalIgnoreCase)
                    || vn.Contains("Copies", StringComparison.OrdinalIgnoreCase)
                    || vn.Contains("Forge", StringComparison.OrdinalIgnoreCase)
                    || vn.Contains("Retain", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return minCount > 0 && (def.Type == CardType.Power || def.SetupWeight > 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldPreferLowestDrawChoice(ushort sourceCardDefId, HotRules rules)
    {
        if (sourceCardDefId == 0 || sourceCardDefId >= rules.Cards.Length)
            return false;
        return rules.Cards[sourceCardDefId].CardId is
            HotCustomCardId.Charge
            or HotCustomCardId.Cleanse
            or HotCustomCardId.Seance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEffectiveCardSetupWeight(HotCardDef def, HotRules rules)
    {
        int sw = def.SetupWeight;
        if (sw > 0)
            return sw;
        if (def.OpCount > 0)
        {
            ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps(def.DefId);
            for (int k = 0; k < ops.Length; k++)
            {
                if (ops[k].Op == HotCardOpKind.ApplyPowerSelf)
                {
                    ushort pDefId = (ushort)ops[k].Arg0;
                    if (pDefId < rules.Powers.Length && rules.Powers[pDefId].SetupWeight > sw)
                        sw = rules.Powers[pDefId].SetupWeight;
                }
            }
        }
        return sw;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeCardBaseQuality(HotCardDef def, HotRules rules)
    {
        if (def.Type is CardType.Curse or CardType.Status or CardType.Quest)
        {
            return def.CardId switch
            {
                HotCustomCardId.Disintegration => -350,
                HotCustomCardId.Amnesia => -360,
                HotCustomCardId.MindRot => -380,
                HotCustomCardId.WasteAway => -420,
                HotCustomCardId.Sloth => -440,
                _ => -400,
            };
        }
        if (def.IsStrikeTag || def.IsDefendTag)
            return 60;

        int quality = def.Type switch
        {
            CardType.Power => 280,
            CardType.Skill => 200,
            CardType.Attack => 190,
            _ => 120,
        };
        quality += def.Rarity switch
        {
            CardRarity.Rare => 90,
            CardRarity.Uncommon => 50,
            CardRarity.Common => 20,
            _ => 10,
        };
        quality += Math.Min(GetEffectiveCardSetupWeight(def, rules) * 4, 140);
        if (def.BaseCost == 0)
            quality += 40;
        else if (def.BaseCost == 1)
            quality += 15;
        return quality;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeCardInstanceQuality(
        in CombatHotState s,
        in HotCard c,
        HotCardDef def,
        HotColdSidecar? cold,
        HotRules rules,
        int unblockedIncoming = 0,
        int availableEnergy = -1,
        bool isUpgradePrompt = false,
        HotCardRoleFlags[]? cardRoles = null,
        bool hasRetainHand = false,
        HotChoiceKind choiceKind = HotChoiceKind.None,
        HotChoiceIntent choiceIntent = HotChoiceIntent.Unknown,
        bool hasPlayerHex = false,
        byte hexedAfflId = 0,
        bool hasImmediateExhaustPayoff = false,
        bool hasActiveSandpit = false,
        bool guardsUnderThreat = false)
    {
        bool isEthereal = (c.LocalKeywordsMask & HotCardKeywordMask.Ethereal) != 0
            || (hasPlayerHex && hexedAfflId != 0 && c.AfflId == hexedAfflId);
        bool isUnplayable = (c.LocalKeywordsMask & HotCardKeywordMask.Unplayable) != 0;

        if (def.Type is CardType.Curse or CardType.Status or CardType.Quest)
        {
            if (def.CardId == HotCustomCardId.FranticEscape && hasActiveSandpit)
                return choiceIntent == HotChoiceIntent.PutOnDrawTop ? 280 : 320;

            if (choiceKind == HotChoiceKind.GeneratedCard)
                return ComputeCardBaseQuality(def, rules);

            if (choiceIntent == HotChoiceIntent.PutOnDrawTop)
            {
                // HandCard PutOnDrawTop uses preferLowestQuality=true (so high positive prevents putting clutter on draw top);
                // DiscardPile PutOnDrawTop uses preferLowestQuality=false (so negative prevents picking clutter from discard).
                if (choiceKind == HotChoiceKind.HandCard)
                    return (isEthereal || def.CardId == HotCustomCardId.Void) ? 750 : 600;
                return (isEthereal || def.CardId == HotCustomCardId.Void) ? -650 : -500;
            }

            bool isDestructiveIntent = choiceIntent is
                HotChoiceIntent.Discard
                or HotChoiceIntent.DiscardAndDraw
                or HotChoiceIntent.Exhaust
                or HotChoiceIntent.Transform
                or HotChoiceIntent.MakeEthereal
                or HotChoiceIntent.CurseExhaustElseDiscard
                || (choiceIntent == HotChoiceIntent.Unknown && choiceKind == HotChoiceKind.HandCard);

            if (!isDestructiveIntent)
                return isUnplayable ? -450 : ComputeCardBaseQuality(def, rules);

            int hazardScore = def.CardId switch
            {
                HotCustomCardId.BadLuck => -950,
                HotCustomCardId.Regret => -900,
                HotCustomCardId.Beckon => -840,
                HotCustomCardId.Wither => -820,
                HotCustomCardId.Toxic => -800,
                HotCustomCardId.Enthralled => -780,
                HotCustomCardId.Normality => -760,
                HotCustomCardId.Infection => -740,
                HotCustomCardId.Doubt or HotCustomCardId.Shame => -720,
                HotCustomCardId.Burn or HotCustomCardId.Decay => -700,
                HotCustomCardId.Debt => -660,
                _ => 0,
            };
            if (hazardScore != 0)
            {
                if (choiceIntent == HotChoiceIntent.CurseExhaustElseDiscard && def.Type == CardType.Curse && !isEthereal)
                    hazardScore -= 120;
                return hazardScore;
            }

            if (isEthereal)
            {
                if (choiceKind == HotChoiceKind.HandCard)
                {
                    return choiceIntent switch
                    {
                        HotChoiceIntent.Discard => def.CardId == HotCustomCardId.Void ? 145 : 105,
                        HotChoiceIntent.DiscardAndDraw => def.CardId == HotCustomCardId.Void ? 130 : 85,
                        HotChoiceIntent.Exhaust => hasImmediateExhaustPayoff
                            ? 72
                            : (def.CardId == HotCustomCardId.Void ? 115 : 105),
                        HotChoiceIntent.CurseExhaustElseDiscard => def.Type == CardType.Curse
                            ? (hasImmediateExhaustPayoff ? 72 : 105)
                            : (def.CardId == HotCustomCardId.Void ? 145 : 105),
                        HotChoiceIntent.Transform => guardsUnderThreat ? 70 : 85,
                        _ => def.CardId == HotCustomCardId.Void ? 145 : 105,
                    };
                }

                // DrawPile Exhaust/Transform (Cleanse/Charge/Seance): Void costs -1 draw & -1 energy if drawn.
                return def.CardId == HotCustomCardId.Void ? -750 : -300;
            }

            int clutterScore;
            if ((c.LocalKeywordsMask & HotCardKeywordMask.Retain) != 0 && isUnplayable)
                clutterScore = -640;
            else if (isUnplayable || def.Type == CardType.Quest)
                clutterScore = -500;
            else if (def.CardId is HotCustomCardId.Debris or HotCustomCardId.SporeMind)
                clutterScore = -420;
            else if (def.CardId == HotCustomCardId.Slimed)
                clutterScore = -380;
            else
                clutterScore = -400;

            if (choiceIntent == HotChoiceIntent.CurseExhaustElseDiscard && def.Type == CardType.Curse)
                clutterScore -= 120;
            return clutterScore;
        }

        if (isUnplayable)
        {
            if (choiceKind == HotChoiceKind.HandCard && choiceIntent == HotChoiceIntent.PutOnDrawTop)
                return 550;
            if (def.CardId == HotCustomCardId.Tactician)
                return choiceIntent is HotChoiceIntent.Discard or HotChoiceIntent.DiscardAndDraw or HotChoiceIntent.CurseExhaustElseDiscard ? -920 : 180;
            if (def.CardId == HotCustomCardId.Reflex)
                return choiceIntent is HotChoiceIntent.Discard or HotChoiceIntent.DiscardAndDraw or HotChoiceIntent.CurseExhaustElseDiscard ? -880 : 180;
            return -450;
        }

        int quality = ComputeCardBaseQuality(def, rules);
        if (def.CardId == HotCustomCardId.SovereignBlade)
        {
            int forgedDelta = Math.Max((int)c.Var0Delta, c.CardPrivate);
            if (forgedDelta > 0)
                quality += Math.Min(forgedDelta * 8, 240);
        }

        if (isUpgradePrompt)
        {
            // RO-01: Suppress the +35 already-upgraded bonus during upgrade prompts and strongly prefer
            // cards that are not yet maxed and gain real cost/value improvements from upgrading.
            if (c.UpgradeLevel >= def.MaxUpgradeLevel)
            {
                quality -= 300;
            }
            else
            {
                if (def.BaseCost > 0 && def.UpgradedCost >= 0 && def.UpgradedCost < def.BaseCost)
                    quality += (def.BaseCost - def.UpgradedCost) * 70;
                int dmgGain = Math.Max(
                    0,
                    def.UpgradedDamage * Math.Max(1, (int)def.UpgradedHits)
                        - def.BaseDamage * Math.Max(1, (int)def.BaseHits));
                int blkGain = Math.Max(0, def.UpgradedBlock - def.BaseBlock);
                int magGain = Math.Max(0, def.UpgradedMagic - def.BaseMagic);
                quality += Math.Min(dmgGain * 4 + blkGain * 5 + magGain * 10, 90);
            }
        }
        else if (c.UpgradeLevel > 0)
        {
            quality += 35;
        }

        bool isCostsX = (c.Flags & HotCardFlags.CostsX) != 0;
        int effCost = isCostsX
            ? 0
            : Math.Max(0, HotCombatEngine.GetEffectiveEnergyCost(in s, in c, cold, rules, isInPlayablePile: true));

        if (choiceIntent == HotChoiceIntent.Discount)
        {
            if (isCostsX)
            {
                quality -= 200;
            }
            else
            {
                int starCost = Math.Max(0, HotCombatEngine.GetEffectiveStarCost(in s, in c, cold, rules, isInPlayablePile: true));
                quality += Math.Min(effCost, 4) * 80 + Math.Min(starCost, 3) * 60;
            }
        }
        else if (!isCostsX && (effCost == 0 || HotCostModifiers.GetLocalEnergyCost(in c, cold) == 0))
        {
            quality += 30;
        }

        if (choiceKind == HotChoiceKind.HandCard
            && choiceIntent == HotChoiceIntent.PutOnDrawTop
            && !isCostsX
            && effCost > s.Energy
            && quality >= 120)
        {
            // HandCard PutOnDrawTop uses preferLowestQuality=true: prioritize putting back a strong card
            // that cannot be afforded this turn (0..30) ahead of safe playable basics (60) and core playable cards (170..500+).
            bool cardRetained = hasRetainHand
                || HotCombatEngine.HasEffectiveRetainKeyword(in s, in c, rules)
                || (c.Flags & HotCardFlags.SingleTurnRetain) != 0;
            if (!cardRetained)
                return Math.Max(0, 35 - Math.Min(effCost, 3) * 10);
        }

        bool affordableNow = availableEnergy < 0 || effCost <= availableEnergy;

        // RO-01: Context-aware block urgency under unblocked incoming attack so Defend (60)
        // outranks generic 190/200 non-block picks when affordable and facing heavy threat.
        if (unblockedIncoming > 0 && (def.GainsBlock || def.IsDefendTag) && affordableNow)
        {
            int rawBlock = def.GetBlock(c.UpgradeLevel, c.Var1Delta);
            if (rawBlock <= 0)
                rawBlock = 5;
            int usefulBlock = Math.Min(rawBlock, unblockedIncoming);
            bool lethal = unblockedIncoming >= s.Player.CurrentHp;
            bool heavyThreat = lethal
                || unblockedIncoming >= 12
                || (unblockedIncoming * 4 >= Math.Max(1, s.Player.CurrentHp));
            if (lethal)
                quality += 220 + Math.Min(usefulBlock * 14, 180);
            else if (heavyThreat)
                quality += 170 + Math.Min(usefulBlock * 10, 130);
            else
                quality += 70 + Math.Min(usefulBlock * 8, 80);
        }

        bool isRetained = hasRetainHand
            || HotCombatEngine.HasEffectiveRetainKeyword(in s, in c, rules)
            || (c.Flags & HotCardFlags.SingleTurnRetain) != 0;
        bool hasDraw = (cardRoles != null && (uint)def.DefId < (uint)cardRoles.Length
                && (cardRoles[def.DefId] & HotCardRoleFlags.HasDraw) != 0)
            || def.CardId == HotCustomCardId.CosmicIndifference;

        if (availableEnergy >= 0 && effCost > availableEnergy && !isRetained && !hasDraw)
        {
            int prePenalty = quality;
            bool urgentThreat = unblockedIncoming > 0
                && (unblockedIncoming >= s.Player.CurrentHp
                    || unblockedIncoming >= 12
                    || (unblockedIncoming * 4 >= Math.Max(1, s.Player.CurrentHp)));
            quality -= urgentThreat ? 25 : 15;
            int floor = (!isUpgradePrompt && prePenalty > 80) ? 85 : 10;
            if (!isUpgradePrompt && quality < floor)
                quality = floor;
        }

        return quality;
    }

    private static bool ShouldHoldOrSkipCopyCard(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        int copyCardHandIdx,
        bool attackOrPowerOnly,
        bool canRetain,
        bool lethalThreat)
    {
        int bestHandQuality = int.MinValue;
        int bestHandSetup = 0;

        for (int h = 0; h < s.HandCount; h++)
        {
            if (h == copyCardHandIdx)
                continue;
            ref readonly HotCard c = ref s.Cards[h];
            HotCardDef d = rules.Cards[c.CardDefId];
            if (attackOrPowerOnly && d.Type is not (CardType.Attack or CardType.Power))
                continue;

            int q = ComputeCardInstanceQuality(in s, in c, d, cold, rules);
            int sw = GetEffectiveCardSetupWeight(d, rules);
            if (q > bestHandQuality)
                bestHandQuality = q;
            if (sw > bestHandSetup)
                bestHandSetup = sw;
        }

        // Zero-payoff guard: no eligible target in Hand at all.
        if (bestHandQuality == int.MinValue)
            return true;

        if (!canRetain || lethalThreat || s.DrawCount == 0)
            return false;

        int bestDrawQuality = int.MinValue;
        int bestDrawSetup = 0;
        int drawEnd = s.DrawStart + s.DrawCount;
        for (int dIdx = s.DrawStart; dIdx < drawEnd; dIdx++)
        {
            ref readonly HotCard c = ref s.Cards[dIdx];
            HotCardDef d = rules.Cards[c.CardDefId];
            if (attackOrPowerOnly && d.Type is not (CardType.Attack or CardType.Power))
                continue;

            int q = ComputeCardInstanceQuality(in s, in c, d, cold, rules);
            int sw = GetEffectiveCardSetupWeight(d, rules);
            if (q > bestDrawQuality)
                bestDrawQuality = q;
            if (sw > bestDrawSetup)
                bestDrawSetup = sw;
        }

        if (bestDrawQuality == int.MinValue)
            return false;
        if (bestHandQuality < 0 && bestDrawQuality >= 0)
            return true;
        if (bestHandSetup < 18 && bestDrawSetup >= 18)
            return true;
        if (bestDrawSetup >= bestHandSetup + 15 && bestDrawSetup >= 24)
            return true;
        return bestHandQuality < 280 && bestDrawQuality >= bestHandQuality + 120;
    }

    private static int FindUnblockedEndTurnIndex(
        HotAction[] actionBuf,
        int actionCount,
        ReadOnlySpan<ulong> blockedBits)
    {
        for (int i = 0; i < actionCount; i++)
        {
            if (actionBuf[i].Kind != HotActionKind.EndTurn)
                continue;
            if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                continue;
            return i;
        }
        return -1;
    }

    private static void ComputeFastTurnContext(
        in CombatHotState s,
        HotRules rules,
        in HotEvalLookup lookup,
        Span<int> enemyHp,
        Span<int> enemyBlock,
        Span<int> enemyIncoming,
        Span<byte> enemyVuln,
        out FastTurnContext ctx)
    {
        enemyHp.Clear();
        enemyBlock.Clear();
        enemyIncoming.Clear();
        enemyVuln.Clear();

        int playerStr = 0;
        int playerDex = 0;
        int playerVuln = 0;
        int playerWeak = 0;
        int playerFrail = 0;
        int playerIntangible = 0;
        int playerBuffer = 0;
        int playerAccelerant = 0;
        int playerEndTurnBlock = 0;
        int playerNextTurnBlock = 0;
        int slothRemaining = int.MaxValue;
        int minSandpitTurns = int.MaxValue;
        bool hasActiveScaling = false;
        bool hasRetainHand = lookup.HasRunicPyramid;
        bool preservesExcessBlock = false;
        ushort stratagemDefId = lookup.StratagemDefId;
        bool hasStratagemPower = false;

        Span<int> enemyStr = stackalloc int[HotLimits.MaxEnemies];
        Span<byte> enemyWeak = stackalloc byte[HotLimits.MaxEnemies];
        Span<int> enemyPoison = stackalloc int[HotLimits.MaxEnemies];
        Span<int> enemySteamEruption = stackalloc int[HotLimits.MaxEnemies];
        Span<byte> enemyHasDamageCap = stackalloc byte[HotLimits.MaxEnemies];
        Span<byte> enemyFlutter = stackalloc byte[HotLimits.MaxEnemies];
        Span<byte> enemyHasReattach = stackalloc byte[HotLimits.MaxEnemies];

        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.Amount == 0 || p.PowerDefId == 0)
                continue;

            ushort defId = p.PowerDefId;
            if (p.OwnerSlot == 0)
            {
                if (defId == lookup.StrengthDefId) playerStr += p.Amount;
                else if (defId == lookup.DexterityDefId) playerDex += p.Amount;
                else if (defId == lookup.VulnerableDefId) playerVuln += p.Amount;
                else if (defId == lookup.WeakDefId) playerWeak += p.Amount;
                else if (defId == lookup.FrailDefId) playerFrail += p.Amount;
                else if (defId == lookup.IntangibleDefId) playerIntangible += p.Amount;
                else if (defId == lookup.BufferDefId) playerBuffer += p.Amount;
                else if (defId == lookup.AccelerantDefId) playerAccelerant += p.Amount;
                else if (defId == lookup.SlothDefId && p.Amount > 0)
                {
                    int rem = Math.Max(0, p.Amount - p.Aux0);
                    if (rem < slothRemaining)
                        slothRemaining = rem;
                }
                else if (defId == lookup.MetallicizeDefId || defId == lookup.PlatingDefId) playerEndTurnBlock += p.Amount;
                else if (defId == lookup.BlockNextTurnDefId || defId == lookup.SelfFormingClayDefId || defId == lookup.ToricToughnessDefId) playerNextTurnBlock += p.Amount;
                else if (defId == lookup.BarricadeDefId || defId == lookup.BlurDefId) preservesExcessBlock = true;
                else if ((defId == lookup.RetainHandDefId || defId == lookup.WellLaidPlansDefId) && p.Amount > 0) hasRetainHand = true;

                if (stratagemDefId != 0 && defId == stratagemDefId && p.Amount > 0)
                    hasStratagemPower = true;

                if (!hasActiveScaling && p.Amount > 0 && defId < rules.Powers.Length && rules.Powers[defId].Type != MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff)
                    hasActiveScaling = true;
            }
            else if (p.OwnerSlot >= 3)
            {
                int eSlot = p.OwnerSlot - 3;
                if ((uint)eSlot >= HotLimits.MaxEnemies)
                    continue;
                if (defId == lookup.ReattachDefId && p.Amount > 0)
                    enemyHasReattach[eSlot] = 1;
                else if (defId == lookup.StrengthDefId)
                    enemyStr[eSlot] += p.Amount;
                else if (defId == lookup.WeakDefId && p.Amount > 0)
                    enemyWeak[eSlot] = (byte)Math.Min(255, enemyWeak[eSlot] + p.Amount);
                else if (defId == lookup.VulnerableDefId && p.Amount > 0)
                    enemyVuln[eSlot] = 1;
                else if (defId == lookup.PoisonDefId && p.Amount > 0)
                    enemyPoison[eSlot] += p.Amount;
                else if (defId == lookup.SteamEruptionDefId && p.Amount > 0)
                    enemySteamEruption[eSlot] += p.Amount;
                else if (p.Amount > 0
                    && (defId == lookup.IntangibleDefId
                        || defId == lookup.BufferDefId
                        || defId == lookup.SlipperyDefId
                        || defId == lookup.HardToKillDefId
                        || defId == lookup.HardenedShellDefId))
                {
                    enemyHasDamageCap[eSlot] = 1;
                }
                else if (defId == lookup.FlutterDefId && p.Amount > 0)
                {
                    enemyFlutter[eSlot] = 1;
                }
                else if (defId == lookup.SandpitDefId && p.Amount > 0
                    && (s.Enemies[eSlot].Vital.Flags & HotCreatureFlags.Alive) != 0
                    && p.Amount < minSandpitTurns)
                {
                    minSandpitTurns = p.Amount;
                }
            }
        }

        int frostPassiveBlock = 0;
        int orbCount = s.OrbCount;
        for (int o = 0; o < orbCount; o++)
        {
            HotOrb orb = s.Orbs[o];
            HotOrbId orbId = HotCombatEngine.GetOrbId(rules, orb.OrbTypeId);
            if (orbId == HotOrbId.Frost)
            {
                int triggers = (o == 0 && lookup.HasGoldPlatedCables) ? 2 : 1;
                frostPassiveBlock += Math.Max(0, (int)orb.PassiveVal) * triggers;
            }
        }

        int totalIncoming = 0;
        int steamDamage = 0;
        int steamPhase1Damage = 0;
        int escalatingSteamThreat = 0;
        int aliveCount = 0;
        int revivingCount = 0;
        ushort liveThiefMask = 0;
        ushort liveHopperFlutterMask = 0;
        ushort steamPhase1NeedsWeakMask = 0;
        ushort steamPhase0Mask = 0;
        int rosterCount = s.RosterCount;

        ushort waterfallGiantDefId = lookup.WaterfallGiantDefId;
        for (int r = 0; r < rosterCount; r++)
        {
            byte eSlot = s.ActiveEnemyRoster[r];
            ref readonly HotEnemy enemy = ref s.Enemies[eSlot];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0)
            {
                if (enemy.DeathPhase == HotDeathPhase.Reviving)
                    revivingCount++;
                continue;
            }

            aliveCount++;
            int hp = HotRouteQuality.EnemyHpForProgress(in enemy, waterfallGiantDefId);
            enemyHp[eSlot] = hp;
            enemyBlock[eSlot] = hp > 0 ? Math.Max(0, enemy.Vital.Block) : 0;

            int poison = enemyPoison[eSlot];
            long poisonTickDmg = 0;
            if (poison > 0)
            {
                int ticks = Math.Min(poison, 1 + Math.Max(0, playerAccelerant));
                poisonTickDmg = ((long)ticks * (2L * poison - ticks + 1L)) / 2L;
            }
            bool poisonLethal = hp > 0
                && poisonTickDmg >= hp
                && enemyHasReattach[eSlot] == 0
                && enemyHasDamageCap[eSlot] == 0;

            if (!poisonLethal && hp > 0)
            {
                ushort mDefId = enemy.MonsterDefId;
                if (mDefId != 0
                    && (mDefId == lookup.ThievingHopperMonsterDefId
                        || (!rules.RulesSnapshot.IsBlitz
                            && (mDefId == lookup.FatGremlinMonsterDefId || mDefId == lookup.GremlinMercMonsterDefId))))
                {
                    liveThiefMask |= (ushort)(1 << eSlot);
                    if (mDefId == lookup.ThievingHopperMonsterDefId && enemyFlutter[eSlot] != 0)
                        liveHopperFlutterMask |= (ushort)(1 << eSlot);
                }
            }

            if ((enemy.Flags & HotEnemyFlags.SkipNextMove) != 0 || poisonLethal)
                continue;

            if (enemy.SteamPhase == 1)
            {
                int nextTurnSteamDmg = ScaleEnemyHitFast(
                    enemySteamEruption[eSlot],
                    enemyStr[eSlot],
                    enemyWeak[eSlot] > 1,
                    playerVuln > 1,
                    playerIntangible > 1,
                    in lookup);
                steamPhase1Damage += nextTurnSteamDmg;
                if (enemyWeak[eSlot] <= 1)
                    steamPhase1NeedsWeakMask |= (ushort)(1 << eSlot);
                continue;
            }

            if (enemy.SteamPhase == 0
                && (enemySteamEruption[eSlot] > 0 || (waterfallGiantDefId != 0 && enemy.MonsterDefId == waterfallGiantDefId)))
            {
                steamPhase0Mask |= (ushort)(1 << eSlot);
                int threat = enemySteamEruption[eSlot] + Math.Max(0, enemy.AiRegs[0]);
                if (threat > escalatingSteamThreat)
                    escalatingSteamThreat = threat;
            }

            int inc = EstimateEnemyIncomingDamageFast(
                in enemy,
                rules,
                enemyStr[eSlot],
                enemyWeak[eSlot] != 0,
                playerVuln > 0,
                playerIntangible > 0,
                in lookup);
            enemyIncoming[eSlot] = inc;
            totalIncoming += inc;
            if (enemy.SteamPhase == 2)
                steamDamage = inc;
        }

        int petDefense = 0;
        if ((s.CombatFlags & HotCombatFlags.HasWuppy) != 0 && (s.Wuppy.Flags & HotCreatureFlags.Alive) != 0)
            petDefense += s.Wuppy.CurrentHp;
        if ((s.CombatFlags & HotCombatFlags.HasOsty) != 0 && (s.Osty.Flags & HotCreatureFlags.Alive) != 0)
            petDefense += s.Osty.CurrentHp;
        int defense = s.Player.Block + playerEndTurnBlock + frostPassiveBlock + petDefense;

        // The locked Steam Eruption is a single hit. A remaining Buffer covers it when it is the sole attack.
        if (playerBuffer > 0 && steamDamage == totalIncoming)
            totalIncoming = 0;

        int nextTurnSteamDefense = (preservesExcessBlock ? defense : petDefense) + playerNextTurnBlock;
        int steamNextTurnThreat = (steamPhase1Damage > 0 && playerBuffer <= 0)
            ? Math.Max(0, steamPhase1Damage - nextTurnSteamDefense)
            : 0;

        bool hasHighCostOrXCard = false;
        if (lookup.HasIceCream)
        {
            int liveLimit = Math.Min(s.DiscardStart + s.DiscardCount, s.TotalCardCount);
            for (int idx = 0; idx < liveLimit; idx++)
            {
                ref readonly HotCard c = ref s.Cards[idx];
                if (c.CardDefId == 0 || c.CardDefId >= rules.Cards.Length)
                    continue;
                HotCardDef d = rules.Cards[c.CardDefId];
                if (d.Type is CardType.Status or CardType.Curse)
                    continue;
                if ((c.Flags & HotCardFlags.CostsX) != 0
                    || (c.UpgradeLevel > 0 ? d.UpgradedCost : d.BaseCost) >= 2)
                {
                    hasHighCostOrXCard = true;
                    break;
                }
            }
        }

        ctx = new FastTurnContext
        {
            UnblockedIncoming = Math.Max(0, totalIncoming - defense),
            MinSandpitTurns = minSandpitTurns,
            SteamNextTurnThreat = steamNextTurnThreat,
            EscalatingSteamThreat = escalatingSteamThreat,
            PlayerStrength = playerStr,
            PlayerDexterity = playerDex,
            AliveEnemies = aliveCount,
            RevivingEnemies = revivingCount,
            SlothPlaysRemaining = slothRemaining,
            PlayerWeak = playerWeak > 0,
            PlayerFrail = playerFrail > 0,
            HasActiveScaling = hasActiveScaling || orbCount > 0,
            HasRetainHand = hasRetainHand,
            PreservesExcessBlock = preservesExcessBlock,
            HasStratagemPower = hasStratagemPower,
            HasHighCostOrXCardInLiveDeck = hasHighCostOrXCard,
            LiveThiefMask = liveThiefMask,
            LiveHopperFlutterMask = liveHopperFlutterMask,
            SteamPhase1NeedsWeakMask = steamPhase1NeedsWeakMask,
            SteamPhase0Mask = steamPhase0Mask,
            HasLiveEscapingThief = liveThiefMask != 0,
        };
    }

    private struct HandCardScoreInfo
    {
        public HotCardDef Def;
        public int EnergyCost;
        public int StarCost;
        public HotRolloutCardMetaFlags MetaFlags;
        public int EffectiveSetupWeight;
        public int CardGrowthBudget;
        public int EstBlock;
        public TargetType EffTarget;
        public int BaseDmg;
        public int EstHits;
        public int EstPerHit;
        public int AllEnemiesDmg;
        public int AllEnemiesKills;
        public int AllEnemiesKilledIncoming;
        public int EarlyReturnScore;
        public int EffectiveX;
        public bool HasEarlyReturn;
        public bool IsCostsX;
        public bool IsRetained;
        public bool IsPureBlockCard;
        public bool IsFatalFinisher;
        public bool IsPlayableGrowth;
        public bool AdvancesRelic;
        public bool IsCardPlayTarget;
    }

    private static int SelectBestPilotAction(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotAction[] actionBuf,
        int actionCount,
        ReadOnlySpan<int> handEnergyCosts,
        ReadOnlySpan<int> handStarCosts,
        ReadOnlySpan<ulong> blockedBits,
        in FastTurnContext ctx,
        ReadOnlySpan<int> enemyHp,
        ReadOnlySpan<int> enemyBlock,
        ReadOnlySpan<int> enemyIncoming,
        ReadOnlySpan<byte> enemyVuln,
        RolloutPilotKind pilot,
        bool aggressiveSteamRace = false)
    {
        int bestIdx = -1;
        int bestPriority = int.MinValue;

        // Check whether any non-retained playable card exists (used by Pilot B to naturally defer
        // non-lethal retained scaling attacks without any card-ID hardcoding).
        bool hasNonRetainedCardOption = false;
        if (pilot == RolloutPilotKind.SetupFirst)
        {
            int prevCheckedHand = -1;
            for (int i = 0; i < actionCount; i++)
            {
                if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                    continue;
                HotAction act = actionBuf[i];
                if (act.Kind != HotActionKind.PlayCard || act.SlotOrHandIdx >= s.HandCount || act.SlotOrHandIdx == prevCheckedHand)
                    continue;
                prevCheckedHand = act.SlotOrHandIdx;
                ref readonly HotCard hc = ref s.Cards[act.SlotOrHandIdx];
                HotCardDef hd = rules.Cards[hc.CardDefId];
                if (hd.Type is CardType.Status or CardType.Curse)
                    continue;
                bool isRetained = HotCombatEngine.HasEffectiveRetainKeyword(in s, in hc, rules)
                    || (hc.Flags & HotCardFlags.SingleTurnRetain) != 0;
                if (!isRetained)
                {
                    hasNonRetainedCardOption = true;
                    break;
                }
            }
        }

        bool lethalThreat = ctx.UnblockedIncoming >= s.Player.CurrentHp;
        int missingHp = Math.Max(0, s.Player.MaxHp - s.Player.CurrentHp);

        HandUpgradeContext upgradeCtx = default;
        if (!lethalThreat && policy.HasRootUpgradeSource && evalLookup.CardRoles != null)
        {
            HotCardRoleFlags[] cardRoles = evalLookup.CardRoles;
            int minUpgEnergy = int.MaxValue;
            int minUpgStars = int.MaxValue;
            int firstUpgradeHandIdx = -1;
            int playableUpgradeCount = 0;

            for (int i = 0; i < actionCount; i++)
            {
                if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                    continue;
                HotAction act = actionBuf[i];
                if (act.Kind != HotActionKind.PlayCard || act.SlotOrHandIdx >= s.HandCount)
                    continue;
                ref readonly HotCard hc = ref s.Cards[act.SlotOrHandIdx];
                if ((uint)hc.CardDefId >= (uint)cardRoles.Length
                    || (cardRoles[hc.CardDefId] & HotCardRoleFlags.UpgradesHand) == 0)
                    continue;
                int hIdx = act.SlotOrHandIdx;
                int eCost = (uint)hIdx < (uint)handEnergyCosts.Length
                    ? handEnergyCosts[hIdx]
                    : Math.Max(0, HotCombatEngine.GetEffectiveEnergyCost(in s, in hc, cold, rules, isInPlayablePile: true));
                int sCost = (uint)hIdx < (uint)handStarCosts.Length
                    ? handStarCosts[hIdx]
                    : Math.Max(0, HotCombatEngine.GetEffectiveStarCost(in s, in hc, cold, rules, isInPlayablePile: true));
                if (eCost < minUpgEnergy || (eCost == minUpgEnergy && sCost < minUpgStars))
                {
                    minUpgEnergy = eCost;
                    minUpgStars = sCost;
                }
                if (firstUpgradeHandIdx < 0)
                    firstUpgradeHandIdx = act.SlotOrHandIdx;
                playableUpgradeCount++;
            }

            if (playableUpgradeCount > 0)
            {
                bool hasUpgradableTarget = false;
                for (int h = 0; h < s.HandCount; h++)
                {
                    if (playableUpgradeCount == 1 && h == firstUpgradeHandIdx)
                        continue;
                    ref readonly HotCard hc = ref s.Cards[h];
                    if (hc.CardDefId == 0 || hc.CardDefId >= rules.Cards.Length)
                        continue;
                    HotCardDef hd = rules.Cards[hc.CardDefId];
                    if (hd.Type is CardType.Status or CardType.Curse)
                        continue;
                    if (hc.UpgradeLevel < hd.MaxUpgradeLevel)
                    {
                        hasUpgradableTarget = true;
                        break;
                    }
                }

                bool hasAffordableDraw = false;
                int maxHand = s.MaxHandSize > 0 ? s.MaxHandSize : 10;
                if (ctx.SlothPlaysRemaining > 1 && s.HandCount < maxHand && (s.DrawCount + s.DiscardCount) > 0)
                {
                    for (int i = 0; i < actionCount; i++)
                    {
                        if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                            continue;
                        HotAction act = actionBuf[i];
                        if (act.Kind != HotActionKind.PlayCard || act.SlotOrHandIdx >= s.HandCount)
                            continue;
                        ref readonly HotCard hc = ref s.Cards[act.SlotOrHandIdx];
                        if ((uint)hc.CardDefId >= (uint)cardRoles.Length)
                            continue;
                        HotCardRoleFlags rf = cardRoles[hc.CardDefId];
                        if ((rf & HotCardRoleFlags.HasDraw) == 0
                            || (rf & (HotCardRoleFlags.UpgradesHand | HotCardRoleFlags.HasSelfHpLoss)) != 0)
                            continue;
                        int dIdx = act.SlotOrHandIdx;
                        int dEnergy = (uint)dIdx < (uint)handEnergyCosts.Length
                            ? handEnergyCosts[dIdx]
                            : Math.Max(0, HotCombatEngine.GetEffectiveEnergyCost(in s, in hc, cold, rules, isInPlayablePile: true));
                        int dStars = (uint)dIdx < (uint)handStarCosts.Length
                            ? handStarCosts[dIdx]
                            : Math.Max(0, HotCombatEngine.GetEffectiveStarCost(in s, in hc, cold, rules, isInPlayablePile: true));
                        if (dEnergy + minUpgEnergy <= s.Energy && dStars + minUpgStars <= s.Stars)
                        {
                            hasAffordableDraw = true;
                            break;
                        }
                    }
                }

                upgradeCtx = new HandUpgradeContext
                {
                    Active = true,
                    HasAffordableDraw = hasAffordableDraw,
                    HasUpgradableTarget = hasUpgradableTarget,
                    MinEnergyCost = minUpgEnergy,
                    MinStarCost = minUpgStars,
                };
            }
        }

        RolloutStrategyContext strat = default;
        if (policy.HasAnyStrategyTargets)
        {
            BuildRolloutStrategyContext(
                in s,
                cold,
                rules,
                in policy,
                actionBuf,
                actionCount,
                blockedBits,
                in ctx,
                enemyHp,
                enemyBlock,
                enemyVuln,
                pilot,
                lethalThreat,
                out strat);
        }

        int cachedHandIdx = -1;
        HandCardScoreInfo cardInfo = default;

        for (int i = 0; i < actionCount; i++)
        {
            if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                continue;

            HotAction act = actionBuf[i];
            int prio;

            if (act.Kind == HotActionKind.TurnSetup)
            {
                prio = 2_000_000;
            }
            else if (act.Kind == HotActionKind.EndTurn)
            {
                prio = 0;
            }
            else if (act.Kind == HotActionKind.PlayCard && act.SlotOrHandIdx < s.HandCount)
            {
                int handIdx = act.SlotOrHandIdx;
                if (handIdx != cachedHandIdx)
                {
                    cachedHandIdx = handIdx;
                    PrepareHandCardScoreInfo(
                        in s,
                        cold,
                        rules,
                        in policy,
                        in evalLookup,
                        handIdx,
                        handEnergyCosts,
                        handStarCosts,
                        in ctx,
                        in strat,
                        enemyHp,
                        enemyBlock,
                        enemyIncoming,
                        enemyVuln,
                        lethalThreat,
                        out cardInfo);
                }

                prio = cardInfo.HasEarlyReturn
                    ? cardInfo.EarlyReturnScore
                    : ScorePreparedPlayCardAction(
                        in s,
                        rules,
                        in policy,
                        in cardInfo,
                        act.TargetEnemySlot,
                        in ctx,
                        in strat,
                        in upgradeCtx,
                        enemyHp,
                        enemyBlock,
                        enemyIncoming,
                        enemyVuln,
                        pilot,
                        lethalThreat,
                        missingHp,
                        hasNonRetainedCardOption,
                        aggressiveSteamRace);
            }
            else
            {
                continue;
            }

            if (bestIdx < 0 || prio > bestPriority)
            {
                bestIdx = i;
                bestPriority = prio;
            }
        }

        return bestIdx;
    }

    private static void BuildRolloutStrategyContext(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        HotAction[] actionBuf,
        int actionCount,
        ReadOnlySpan<ulong> blockedBits,
        in FastTurnContext ctx,
        ReadOnlySpan<int> enemyHp,
        ReadOnlySpan<int> enemyBlock,
        ReadOnlySpan<byte> enemyVuln,
        RolloutPilotKind pilot,
        bool lethalThreat,
        out RolloutStrategyContext strat)
    {
        strat = default;
        bool pureGrowthUnsatisfied = policy.HasPureGrowthTargets && !policy.AreBoundedGrowthTargetsSatisfied(in s);
        bool cardPlayTargetUnsatisfied = policy.HasCardPlayTargets && !policy.AreCardPlayTargetsSatisfied(in s);
        ulong unsatisfiedRelicMask = 0UL;
        int relicDistance = 0;
        if (policy.HasRelicTargets)
        {
            RelicCounterEvaluation reIfWin = policy.EvaluateRelicCounters(in s, won: true);
            unsatisfiedRelicMask = reIfWin.TargetMask & ~reIfWin.SatisfiedMask;
            relicDistance = reIfWin.Distance;
        }
        bool relicUnsatisfied = unsatisfiedRelicMask != 0UL;
        if (!pureGrowthUnsatisfied && !relicUnsatisfied && !cardPlayTargetUnsatisfied)
            return;

        bool hasEmptyPotionSlot = pureGrowthUnsatisfied && HasEmptyPotionSlot(in s);
        bool hasAnyNonMinion = pureGrowthUnsatisfied && HasAnyNonMinionLivingEnemy(in s, rules);

        strat.Active = true;
        strat.PureGrowthUnsatisfied = pureGrowthUnsatisfied;
        strat.RelicUnsatisfied = relicUnsatisfied;
        strat.CardPlayTargetUnsatisfied = cardPlayTargetUnsatisfied;
        strat.UnsatisfiedRelicMask = unsatisfiedRelicMask;
        strat.RelicDistance = relicDistance;
        strat.HasEmptyPotionSlot = hasEmptyPotionSlot;
        strat.HasAnyNonMinionEnemy = hasAnyNonMinion;

        // Check whether any unblocked playable attack can end combat right now.
        if (ctx.RevivingEnemies == 0 && ctx.AliveEnemies > 0)
        {
            for (int i = 0; i < actionCount; i++)
            {
                if ((uint)i < 256u && (blockedBits[i >> 6] & (1UL << (i & 63))) != 0)
                    continue;
                HotAction act = actionBuf[i];
                if (act.Kind != HotActionKind.PlayCard || act.SlotOrHandIdx >= s.HandCount)
                    continue;
                ref readonly HotCard c = ref s.Cards[act.SlotOrHandIdx];
                HotCardDef d = rules.Cards[c.CardDefId];
                if (d.Type != CardType.Attack)
                    continue;
                int baseDmg = d.GetDamage(c.UpgradeLevel, c.Var0Delta);
                if (baseDmg <= 0)
                    continue;
                int hits = d.GetHits(c.UpgradeLevel);
                int perHit = Math.Max(0, baseDmg + ctx.PlayerStrength);
                if (ctx.PlayerWeak)
                    perHit = (perHit * 75) / 100;
                TargetType et = HotCombatEngine.GetEffectiveCardTargetType(in s, in c, d, rules);
                int kills = 0;
                if (et == TargetType.AnyEnemy && (uint)act.TargetEnemySlot < HotLimits.MaxEnemies)
                {
                    int eSlot = act.TargetEnemySlot;
                    int scaled = enemyVuln[eSlot] != 0 ? (perHit * 150) / 100 : perHit;
                    if (enemyHp[eSlot] > 0 && scaled * hits >= enemyHp[eSlot] + enemyBlock[eSlot])
                        kills = 1;
                }
                else if (et == TargetType.AllEnemies)
                {
                    int rosterCount = s.RosterCount;
                    for (int r = 0; r < rosterCount; r++)
                    {
                        byte eSlot = s.ActiveEnemyRoster[r];
                        if (enemyHp[eSlot] <= 0)
                            continue;
                        int scaled = enemyVuln[eSlot] != 0 ? (perHit * 150) / 100 : perHit;
                        if (scaled * hits >= enemyHp[eSlot] + enemyBlock[eSlot])
                            kills++;
                    }
                }
                if (kills >= ctx.AliveEnemies)
                {
                    strat.HasLethalInHand = true;
                    break;
                }
            }
        }

        // Scan Hand + Draw (and Discard if Draw is low) for unplayed growth / counter-advancing cards & remaining HP budget.
        bool hasUnplayedGrowth = false;
        bool hasCounterOrTurnTick = (unsatisfiedRelicMask & TurnTickRelicMask) != 0UL;
        int growthBudgetSum = 0;
        int madScienceCount = s.Growth[9];

        int liveLimit = s.DrawCount < 5
            ? (s.DiscardStart + s.DiscardCount)
            : (s.DrawStart + s.DrawCount);
        for (int idx = 0; idx < liveLimit; idx++)
        {
            // Skip gap if any between Hand and Draw (none in packed layout: Hand[0..HandCount), Draw[DrawStart..), Discard[DiscardStart..))
            ref readonly HotCard c = ref s.Cards[idx];
            if (c.CardDefId == 0 || c.CardDefId >= rules.Cards.Length)
                continue;
            HotCardDef d = rules.Cards[c.CardDefId];
            if (d.Type is CardType.Status or CardType.Curse)
                continue;

            if (pureGrowthUnsatisfied)
            {
                int b = GetGrowthCardBudget(
                    in c, d, rules, in policy, hasEmptyPotionSlot, hasAnyNonMinion, madScienceCount,
                    out _, out _);
                if (b >= 0)
                {
                    hasUnplayedGrowth = true;
                    if (growthBudgetSum < 60)
                        growthBudgetSum += b;
                }
            }

            if (relicUnsatisfied && !hasCounterOrTurnTick)
            {
                bool exhaustsCard = (c.LocalKeywordsMask & HotCardKeywordMask.Exhaust) != 0
                    || (c.Flags & HotCardFlags.ExhaustOnNextPlay) != 0;
                int starCost = Math.Max(0, HotCombatEngine.GetEffectiveStarCost(in s, in c, cold, rules, isInPlayablePile: false));
                if (CardAdvancesUnsatisfiedRelic(d.Type, exhaustsCard, starCost, unsatisfiedRelicMask))
                    hasCounterOrTurnTick = true;
            }
        }

        int relicBudgetSum = 0;
        if (relicUnsatisfied && policy.RelicTargets != null)
        {
            HotRelicTargetEntry[] relicTargets = policy.RelicTargets;
            for (int i = 0; i < relicTargets.Length; i++)
            {
                HotRelicTargetEntry entry = relicTargets[i];
                if ((unsatisfiedRelicMask & (1UL << (int)entry.Id)) != 0UL && entry.HpAllowance > 0)
                    relicBudgetSum += entry.HpAllowance;
            }
        }

        int spentSoFar = Math.Max(0, policy.InitialPlayerHp - s.Player.CurrentHp);
        int remainingBudget = Math.Max(0, growthBudgetSum + relicBudgetSum - spentSoFar);
        strat.RemainingStrategyBudget = remainingBudget;

        if (pilot == RolloutPilotKind.SetupFirst
            && !lethalThreat
            && (hasUnplayedGrowth || hasCounterOrTurnTick))
        {
            int hpAfterHit = s.Player.CurrentHp - ctx.UnblockedIncoming;
            bool comfortablySafe = ctx.UnblockedIncoming == 0
                || (hpAfterHit > Math.Max(4, s.Player.MaxHp / 4) && ctx.UnblockedIncoming <= remainingBudget);
            if (comfortablySafe)
                strat.HoldLastEnemyLethal = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasEmptyPotionSlot(in CombatHotState s)
    {
        int slots = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        for (int i = 0; i < slots; i++)
        {
            if (s.Potions[i] == 0)
                return true;
        }
        return false;
    }

    private static bool HasAnyNonMinionLivingEnemy(in CombatHotState s, HotRules rules)
    {
        ushort minionDefId = rules.GetPowerDefId(HotPowerId.MinionPower);
        ushort waterfallGiantDefId = rules.GetMonsterDefId(HotMonsterId.WaterfallGiant);
        int rosterCount = s.RosterCount;
        for (int r = 0; r < rosterCount; r++)
        {
            byte eSlot = s.ActiveEnemyRoster[r];
            ref readonly HotEnemy enemy = ref s.Enemies[eSlot];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0 || HotRouteQuality.EnemyHpForProgress(in enemy, waterfallGiantDefId) <= 0)
                continue;
            if (minionDefId == 0)
                return true;
            byte creatureSlot = (byte)(3 + eSlot);
            bool isMinion = false;
            int pCount = s.PowerCount;
            for (int p = 0; p < pCount; p++)
            {
                ref readonly HotPower pw = ref s.Powers[p];
                if (pw.OwnerSlot == creatureSlot && pw.PowerDefId == minionDefId && pw.Amount > 0)
                {
                    isMinion = true;
                    break;
                }
            }
            if (!isMinion)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMadScienceImprovement(in HotCard card, HotCardDef def)
    {
        if (def.CardId != HotCustomCardId.MadScience)
            return false;
        CardType msType = (CardType)(card.CardPrivate & 0xFFFF);
        if (msType == CardType.None)
            msType = def.Type;
        int rider = (card.CardPrivate >> 16) & 0xFFFF;
        return msType == CardType.Power && rider == 9; // HotTinkerRiderEffect.Improvement == 9
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsGoopyDeckBacked(in HotCard card, HotRules rules)
        => (card.Flags & HotCardFlags.HasDeckVersion) != 0
            && card.EnchId != 0
            && card.EnchId < rules.Enchantments.Length
            && rules.Enchantments[card.EnchId].EnchantmentId == HotEnchantmentId.Goopy;

    private static int GetGrowthCardBudget(
        in HotCard card,
        HotCardDef def,
        HotRules rules,
        in HotSearchPolicy policy,
        bool hasEmptyPotionSlot,
        bool hasAnyNonMinionEnemy,
        int madScienceCount,
        out bool isFatalFinisher,
        out bool isPlayableGrowth)
    {
        isFatalFinisher = false;
        isPlayableGrowth = false;
        GrowthValues b = policy.EffectiveGrowthBudgets;
        int budget = -1;

        switch (def.CardId)
        {
            case HotCustomCardId.HandOfGreed:
                if (hasAnyNonMinionEnemy) { isFatalFinisher = true; budget = Math.Max(budget, b.HandOfGreed); }
                break;
            case HotCustomCardId.TheHunt:
                if (hasAnyNonMinionEnemy) { isFatalFinisher = true; budget = Math.Max(budget, b.TheHunt); }
                break;
            case HotCustomCardId.Feed:
                if (hasAnyNonMinionEnemy) { isFatalFinisher = true; budget = Math.Max(budget, b.Feed); }
                break;
            case HotCustomCardId.Royalties:
                isPlayableGrowth = true;
                budget = Math.Max(budget, b.Royalties);
                break;
            case HotCustomCardId.Alchemize:
                if (!policy.HasSozu && hasEmptyPotionSlot)
                {
                    isPlayableGrowth = true;
                    budget = Math.Max(budget, b.Alchemize);
                }
                break;
            case HotCustomCardId.GeneticAlgorithm:
                if ((card.Flags & HotCardFlags.HasDeckVersion) != 0)
                {
                    isPlayableGrowth = true;
                    budget = Math.Max(budget, b.GeneticAlgorithm);
                }
                break;
            case HotCustomCardId.TheScythe:
                if ((card.Flags & HotCardFlags.HasDeckVersion) != 0)
                {
                    isPlayableGrowth = true;
                    budget = Math.Max(budget, b.TheScythe);
                }
                break;
            case HotCustomCardId.ForbiddenGrimoire:
                isPlayableGrowth = true;
                budget = Math.Max(budget, b.ForbiddenGrimoire);
                break;
            case HotCustomCardId.MadScience:
                if (IsMadScienceImprovement(in card, def) && madScienceCount < rules.MadScienceUpgradeCapacity)
                {
                    isPlayableGrowth = true;
                    budget = Math.Max(budget, b.MadScience);
                }
                break;
            case HotCustomCardId.ShowOff:
                if (hasAnyNonMinionEnemy)
                {
                    isPlayableGrowth = true;
                    budget = Math.Max(budget, b.ShowOff);
                }
                break;
        }

        if (IsGoopyDeckBacked(in card, rules))
        {
            isPlayableGrowth = true;
            budget = Math.Max(budget, b.Goopy);
        }

        return budget;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CardAdvancesUnsatisfiedRelic(
        CardType cardType,
        bool exhausts,
        int starCost,
        ulong unsatisfiedRelicMask)
    {
        if ((unsatisfiedRelicMask & CardRelicMask) != 0UL)
            return true;
        if ((unsatisfiedRelicMask & AttackRelicMask) != 0UL && cardType == CardType.Attack)
            return true;
        if ((unsatisfiedRelicMask & SkillRelicMask) != 0UL && cardType == CardType.Skill)
            return true;
        if ((unsatisfiedRelicMask & ExhaustRelicMask) != 0UL && exhausts)
            return true;
        if ((unsatisfiedRelicMask & StarRelicMask) != 0UL && starCost > 0)
            return true;
        return false;
    }

    private static bool HasFatalEligibleKillTarget(
        in CombatHotState s,
        HotRules rules,
        TargetType effTarget,
        int targetSlot,
        ReadOnlySpan<int> enemyHp,
        ReadOnlySpan<int> enemyBlock,
        ReadOnlySpan<byte> enemyVuln,
        int perHit,
        int hits)
    {
        if (effTarget == TargetType.AnyEnemy)
        {
            return (uint)targetSlot < HotLimits.MaxEnemies
                && enemyHp[targetSlot] > 0
                && HotCombatEngine.ShouldEnemyDeathTriggerFatal(in s, rules, targetSlot);
        }
        if (effTarget == TargetType.AllEnemies)
        {
            int rosterCount = s.RosterCount;
            for (int r = 0; r < rosterCount; r++)
            {
                byte eSlot = s.ActiveEnemyRoster[r];
                if (enemyHp[eSlot] <= 0)
                    continue;
                int scaled = enemyVuln[eSlot] != 0 ? (perHit * 150) / 100 : perHit;
                if (scaled * hits >= enemyHp[eSlot] + enemyBlock[eSlot]
                    && HotCombatEngine.ShouldEnemyDeathTriggerFatal(in s, rules, eSlot))
                {
                    return true;
                }
            }
            return false;
        }
        return HasAnyNonMinionLivingEnemy(in s, rules);
    }

    private static void PrepareHandCardScoreInfo(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        int handIdx,
        ReadOnlySpan<int> handEnergyCosts,
        ReadOnlySpan<int> handStarCosts,
        in FastTurnContext ctx,
        in RolloutStrategyContext strat,
        ReadOnlySpan<int> enemyHp,
        ReadOnlySpan<int> enemyBlock,
        ReadOnlySpan<int> enemyIncoming,
        ReadOnlySpan<byte> enemyVuln,
        bool lethalThreat,
        out HandCardScoreInfo info)
    {
        info = default;
        ref readonly HotCard card = ref s.Cards[handIdx];
        HotCardDef def = rules.Cards[card.CardDefId];
        info.Def = def;
        info.IsCardPlayTarget = policy.IsCardPlayTargetUnsatisfied(in s, def.CardId);

        int energyCost = (uint)handIdx < (uint)handEnergyCosts.Length
            ? handEnergyCosts[handIdx]
            : Math.Max(0, HotCombatEngine.GetEffectiveEnergyCost(in s, in card, cold, rules, isInPlayablePile: true));
        int starCost = (uint)handIdx < (uint)handStarCosts.Length
            ? handStarCosts[handIdx]
            : Math.Max(0, HotCombatEngine.GetEffectiveStarCost(in s, in card, cold, rules, isInPlayablePile: true));
        info.EnergyCost = energyCost;
        info.StarCost = starCost;

        bool isCostsX = (card.Flags & HotCardFlags.CostsX) != 0;
        info.IsCostsX = isCostsX;
        int effectiveX = 0;
        if (isCostsX)
        {
            effectiveX = HotCombatEngine.ResolveCoreEnergyX(rules, (short)Math.Max(0, s.Energy));
            if (card.UpgradeLevel > 0
                && def.CardId is HotCustomCardId.Cascade or HotCustomCardId.Malaise or HotCustomCardId.MultiCast or HotCustomCardId.Tempest)
            {
                effectiveX += 1;
            }
            info.EffectiveX = effectiveX;
        }

        bool exhausts = (card.LocalKeywordsMask & HotCardKeywordMask.Exhaust) != 0
            || (card.Flags & HotCardFlags.ExhaustOnNextPlay) != 0;
        bool isRetained = HotCombatEngine.HasEffectiveRetainKeyword(in s, in card, rules)
            || (card.Flags & HotCardFlags.SingleTurnRetain) != 0;
        info.IsRetained = isRetained;

        HotRolloutCardMeta[]? cardMeta = evalLookup.RolloutCardMeta;
        HotRolloutCardMetaFlags metaFlags;
        int effectiveSetupWeight;
        if (cardMeta != null && (uint)card.CardDefId < (uint)cardMeta.Length)
        {
            HotRolloutCardMeta m = cardMeta[card.CardDefId];
            metaFlags = m.Flags;
            effectiveSetupWeight = m.EffectiveSetupWeight;
        }
        else
        {
            metaFlags = HotRolloutCardMetaFlags.None;
            if (def.CanHealPlayer) metaFlags |= HotRolloutCardMetaFlags.HasHeal;
            if (def.GainsBlock) metaFlags |= HotRolloutCardMetaFlags.HasBlockOp;
            if (def.Type == CardType.Attack) metaFlags |= HotRolloutCardMetaFlags.HasAttackOp;
            HotCardRoleFlags[]? cardRoles = evalLookup.CardRoles;
            if (cardRoles != null && (uint)card.CardDefId < (uint)cardRoles.Length)
            {
                HotCardRoleFlags rf = cardRoles[card.CardDefId];
                if ((rf & HotCardRoleFlags.HasDraw) != 0) metaFlags |= HotRolloutCardMetaFlags.HasDraw;
                if ((rf & HotCardRoleFlags.HasEnergyOrStarGain) != 0) metaFlags |= HotRolloutCardMetaFlags.HasEnergyOrStarGain;
                if ((rf & HotCardRoleFlags.HasEngineOp) != 0) metaFlags |= HotRolloutCardMetaFlags.HasEngineOp;
                if ((rf & HotCardRoleFlags.HasSelfBuff) != 0) metaFlags |= HotRolloutCardMetaFlags.HasSelfBuff;
                if ((rf & HotCardRoleFlags.HasEnemyDebuff) != 0) metaFlags |= HotRolloutCardMetaFlags.HasEnemyDebuff;
                if ((rf & HotCardRoleFlags.AppliesWeak) != 0) metaFlags |= HotRolloutCardMetaFlags.AppliesWeak | HotRolloutCardMetaFlags.HasEnemyDebuff;
                if ((rf & HotCardRoleFlags.HasBlock) != 0) metaFlags |= HotRolloutCardMetaFlags.HasBlockOp;
                if ((rf & HotCardRoleFlags.HasSelfHpLoss) != 0) metaFlags |= HotRolloutCardMetaFlags.HasSelfHpLoss;
                if ((rf & HotCardRoleFlags.UpgradesHand) != 0) metaFlags |= HotRolloutCardMetaFlags.UpgradesHand;
                if ((rf & HotCardRoleFlags.CarryoverDefense) != 0) metaFlags |= HotRolloutCardMetaFlags.CarryoverDefense;
            }
            effectiveSetupWeight = def.SetupWeight;
        }
        info.MetaFlags = metaFlags;
        info.EffectiveSetupWeight = effectiveSetupWeight;

        bool hasDraw = (metaFlags & HotRolloutCardMetaFlags.HasDraw) != 0;
        bool hasEnergyOrStarGain = (metaFlags & HotRolloutCardMetaFlags.HasEnergyOrStarGain) != 0;
        bool hasEngineOp = (metaFlags & HotRolloutCardMetaFlags.HasEngineOp) != 0;
        bool hasSelfBuff = (metaFlags & HotRolloutCardMetaFlags.HasSelfBuff) != 0;
        bool hasEnemyDebuff = (metaFlags & HotRolloutCardMetaFlags.HasEnemyDebuff) != 0;
        bool hasHeal = (metaFlags & HotRolloutCardMetaFlags.HasHeal) != 0;
        bool hasSelfHpLoss = (metaFlags & HotRolloutCardMetaFlags.HasSelfHpLoss) != 0;
        bool hasBlockOp = (metaFlags & HotRolloutCardMetaFlags.HasBlockOp) != 0;
        bool hasAttackOp = (metaFlags & HotRolloutCardMetaFlags.HasAttackOp) != 0;
        bool upgradesHand = (metaFlags & HotRolloutCardMetaFlags.UpgradesHand) != 0;

        // Score playable Status/Curse cards by real combat payoff (unlocking hand, preventing turn-end HP loss,
        // escaping Sandpit, or cycling/exhausting Slimed/Debris/SporeMind) rather than blanket -200 refusal.
        if (def.Type is CardType.Status or CardType.Curse or CardType.Quest)
        {
            info.HasEarlyReturn = true;
            switch (def.CardId)
            {
                case HotCustomCardId.Enthralled:
                    info.EarlyReturnScore = s.HandCount > 1 && s.Energy >= energyCost ? 1_600 : -200;
                    return;
                case HotCustomCardId.FranticEscape:
                    if (ctx.MinSandpitTurns <= 1)
                        info.EarlyReturnScore = 4_000;
                    else if (ctx.MinSandpitTurns <= 2)
                        info.EarlyReturnScore = 2_500;
                    else if (ctx.MinSandpitTurns < int.MaxValue)
                        info.EarlyReturnScore = ctx.UnblockedIncoming == 0 ? 600 : 250;
                    else
                        info.EarlyReturnScore = -200;
                    return;
                case HotCustomCardId.Beckon:
                    info.EarlyReturnScore = s.Player.CurrentHp <= evalLookup.BeckonHpLoss
                        ? 3_500
                        : (ctx.UnblockedIncoming == 0 ? 1_100 : 750);
                    return;
                case HotCustomCardId.Toxic:
                    if (ctx.UnblockedIncoming > 0 || s.Player.Block < 5)
                        info.EarlyReturnScore = s.Player.CurrentHp <= ctx.UnblockedIncoming + 5 ? 2_200 : 700;
                    else
                        info.EarlyReturnScore = 180;
                    return;
                case HotCustomCardId.Slimed:
                    if (energyCost == 0 && starCost == 0)
                        info.EarlyReturnScore = 180;
                    else if (ctx.UnblockedIncoming == 0 || s.Energy > energyCost)
                        info.EarlyReturnScore = 45;
                    else
                        info.EarlyReturnScore = -120;
                    return;
                default:
                    if (exhausts && !hasSelfHpLoss && energyCost == 0 && starCost == 0)
                        info.EarlyReturnScore = 80;
                    else if (exhausts && !hasSelfHpLoss && ctx.UnblockedIncoming == 0)
                        info.EarlyReturnScore = 25;
                    else
                        info.EarlyReturnScore = -200;
                    return;
            }
        }

        // Zero-payoff & RetainHandPower hold guards (zero heap allocation):
        if (def.CardId == HotCustomCardId.GrandFinale && s.DrawCount > 0)
        {
            info.HasEarlyReturn = true;
            info.EarlyReturnScore = (ctx.HasRetainHand || isRetained) ? -120 : -20;
            return;
        }
        if (def.CardId == HotCustomCardId.CalculatedGamble && s.HandCount <= 1)
        {
            info.HasEarlyReturn = true;
            info.EarlyReturnScore = -120;
            return;
        }
        if (def.CardId is HotCustomCardId.Nightmare or HotCustomCardId.DualWield
            && ShouldHoldOrSkipCopyCard(
                in s,
                cold,
                rules,
                handIdx,
                attackOrPowerOnly: def.CardId == HotCustomCardId.DualWield,
                canRetain: ctx.HasRetainHand || isRetained,
                lethalThreat: lethalThreat))
        {
            info.HasEarlyReturn = true;
            info.EarlyReturnScore = -120;
            return;
        }

        bool isFatalFinisher = false;
        bool isPlayableGrowth = false;
        int cardGrowthBudget = -1;
        bool advancesRelic = false;
        if (strat.Active)
        {
            if (strat.PureGrowthUnsatisfied)
            {
                cardGrowthBudget = GetGrowthCardBudget(
                    in card, def, rules, in policy,
                    strat.HasEmptyPotionSlot, strat.HasAnyNonMinionEnemy, s.Growth[9],
                    out isFatalFinisher, out isPlayableGrowth);
            }
            if (strat.RelicUnsatisfied && !hasSelfHpLoss)
            {
                advancesRelic = CardAdvancesUnsatisfiedRelic(def.Type, exhausts, starCost, strat.UnsatisfiedRelicMask);
            }
        }
        info.IsFatalFinisher = isFatalFinisher;
        info.IsPlayableGrowth = isPlayableGrowth;
        info.CardGrowthBudget = cardGrowthBudget;
        info.AdvancesRelic = advancesRelic;

        if (isCostsX && effectiveX <= 0
            && (exhausts || ctx.HasRetainHand || isRetained || evalLookup.HasIceCream || evalLookup.HasPaelsTears || ctx.SlothPlaysRemaining <= 3)
            && !isPlayableGrowth && !advancesRelic)
        {
            info.HasEarlyReturn = true;
            info.EarlyReturnScore = -80;
            return;
        }

        bool isPureBlockCard = hasBlockOp
            && !hasAttackOp
            && !hasDraw
            && !hasEnergyOrStarGain
            && !hasEngineOp
            && !hasSelfBuff
            && !hasEnemyDebuff
            && !hasHeal
            && !upgradesHand
            && def.Type != CardType.Power;
        info.IsPureBlockCard = isPureBlockCard;
        bool holdZeroIncomingPureBlock = (ctx.HasRetainHand || isRetained) && s.HandCount <= 7;
        bool conserveEnergyPureBlock = energyCost > 0
            && (evalLookup.HasIceCream || (evalLookup.HasPaelsTears && s.Energy <= energyCost));
        if ((holdZeroIncomingPureBlock || conserveEnergyPureBlock)
            && ctx.UnblockedIncoming == 0
            && !ctx.PreservesExcessBlock
            && isPureBlockCard
            && !isPlayableGrowth
            && !advancesRelic)
        {
            info.HasEarlyReturn = true;
            info.EarlyReturnScore = -60;
            return;
        }

        // Estimate generic Block and Damage strictly from HotCardDef + generic combat stats.
        int estBlock = 0;
        if (hasBlockOp)
        {
            int rawBlock = def.GetBlock(card.UpgradeLevel, card.Var1Delta);
            if (rawBlock > 0)
            {
                int b = rawBlock + ctx.PlayerDexterity;
                if (ctx.PlayerFrail)
                    b = (b * 75) / 100;
                estBlock = Math.Max(0, b);
            }
            else
            {
                estBlock = 5;
            }
            if (isCostsX && effectiveX > 0)
                estBlock *= effectiveX;
        }
        info.EstBlock = estBlock;

        TargetType effTarget = HotCombatEngine.GetEffectiveCardTargetType(in s, in card, def, rules);
        info.EffTarget = effTarget;
        info.EstHits = 1;

        if (hasAttackOp)
        {
            int baseDmg = def.GetDamage(card.UpgradeLevel, card.Var0Delta);
            int hits = def.GetHits(card.UpgradeLevel);
            if (isCostsX && effectiveX > 0)
            {
                int hitScale = def.CardId == HotCustomCardId.HeavenlyDrill && effectiveX >= 4
                    ? effectiveX * 2
                    : effectiveX;
                hits = Math.Max(1, hits) * hitScale;
            }
            info.BaseDmg = baseDmg;
            info.EstHits = hits;
            if (baseDmg > 0)
            {
                int perHit = Math.Max(0, baseDmg + ctx.PlayerStrength);
                if (ctx.PlayerWeak)
                    perHit = (perHit * 75) / 100;
                info.EstPerHit = perHit;

                if (effTarget == TargetType.AllEnemies)
                {
                    int totalDmg = 0;
                    int kills = 0;
                    int killedInc = 0;
                    int rosterCount = s.RosterCount;
                    for (int r = 0; r < rosterCount; r++)
                    {
                        byte eSlot = s.ActiveEnemyRoster[r];
                        if (enemyHp[eSlot] <= 0)
                            continue;
                        int scaledHit = enemyVuln[eSlot] != 0 ? (perHit * 150) / 100 : perHit;
                        int dmg = scaledHit * hits;
                        totalDmg += dmg;
                        if (dmg >= enemyHp[eSlot] + enemyBlock[eSlot])
                        {
                            kills++;
                            killedInc += enemyIncoming[eSlot];
                        }
                    }
                    info.AllEnemiesDmg = totalDmg;
                    info.AllEnemiesKills = kills;
                    info.AllEnemiesKilledIncoming = killedInc;
                }
            }
        }
    }

    private static int ScorePreparedPlayCardAction(
        in CombatHotState s,
        HotRules rules,
        in HotSearchPolicy policy,
        in HandCardScoreInfo info,
        int targetSlot,
        in FastTurnContext ctx,
        in RolloutStrategyContext strat,
        in HandUpgradeContext upgradeCtx,
        ReadOnlySpan<int> enemyHp,
        ReadOnlySpan<int> enemyBlock,
        ReadOnlySpan<int> enemyIncoming,
        ReadOnlySpan<byte> enemyVuln,
        RolloutPilotKind pilot,
        bool lethalThreat,
        int missingHp,
        bool hasNonRetainedCardOption,
        bool aggressiveSteamRace = false)
    {
        HotCardDef def = info.Def;
        int energyCost = info.EnergyCost;
        int starCost = info.StarCost;
        bool isRetained = info.IsRetained;
        bool isPureBlockCard = info.IsPureBlockCard;
        HotRolloutCardMetaFlags metaFlags = info.MetaFlags;
        int effectiveSetupWeight = info.EffectiveSetupWeight;

        bool hasDraw = (metaFlags & HotRolloutCardMetaFlags.HasDraw) != 0;
        bool hasEnergyOrStarGain = (metaFlags & HotRolloutCardMetaFlags.HasEnergyOrStarGain) != 0;
        bool hasEngineOp = (metaFlags & HotRolloutCardMetaFlags.HasEngineOp) != 0;
        bool hasSelfBuff = (metaFlags & HotRolloutCardMetaFlags.HasSelfBuff) != 0;
        bool hasEnemyDebuff = (metaFlags & HotRolloutCardMetaFlags.HasEnemyDebuff) != 0;
        bool appliesWeak = (metaFlags & HotRolloutCardMetaFlags.AppliesWeak) != 0;
        bool hasCarryoverDefense = (metaFlags & HotRolloutCardMetaFlags.CarryoverDefense) != 0;
        bool hasHeal = (metaFlags & HotRolloutCardMetaFlags.HasHeal) != 0;
        bool hasSelfHpLoss = (metaFlags & HotRolloutCardMetaFlags.HasSelfHpLoss) != 0;
        bool hasBlockOp = (metaFlags & HotRolloutCardMetaFlags.HasBlockOp) != 0;
        bool hasAttackOp = (metaFlags & HotRolloutCardMetaFlags.HasAttackOp) != 0;
        bool upgradesHand = (metaFlags & HotRolloutCardMetaFlags.UpgradesHand) != 0;
        int rolloutMaxHand = s.MaxHandSize > 0 ? s.MaxHandSize : 10;

        bool isFatalFinisher = info.IsFatalFinisher;
        bool isPlayableGrowth = info.IsPlayableGrowth;
        int cardGrowthBudget = info.CardGrowthBudget;
        bool advancesRelic = info.AdvancesRelic;
        int estBlock = info.EstBlock;
        TargetType effTarget = info.EffTarget;

        int estTotalDmg = 0;
        int estPerHit = info.EstPerHit;
        int estHits = info.EstHits;
        int killsCount = 0;
        int killedIncoming = 0;

        if (hasAttackOp)
        {
            if (info.BaseDmg > 0)
            {
                if (effTarget == TargetType.AnyEnemy && (uint)targetSlot < HotLimits.MaxEnemies)
                {
                    if (enemyHp[targetSlot] > 0)
                    {
                        int scaledHit = enemyVuln[targetSlot] != 0 ? (estPerHit * 150) / 100 : estPerHit;
                        estTotalDmg = scaledHit * estHits;
                        int eTotal = enemyHp[targetSlot] + enemyBlock[targetSlot];
                        if (estTotalDmg >= eTotal)
                        {
                            killsCount = 1;
                            killedIncoming = enemyIncoming[targetSlot];
                        }
                    }
                }
                else if (effTarget == TargetType.AllEnemies)
                {
                    estTotalDmg = info.AllEnemiesDmg;
                    killsCount = info.AllEnemiesKills;
                    killedIncoming = info.AllEnemiesKilledIncoming;
                }
                else
                {
                    estTotalDmg = estPerHit * estHits;
                }
            }
            else
            {
                estTotalDmg = effTarget == TargetType.AllEnemies ? 6 * Math.Max(1, ctx.AliveEnemies) : 6;
            }
        }

        // Immediate fight-ending lethal ALWAYS wins priority in both pilots when no unsatisfied strategy targets remain!
        if (killsCount > 0 && killsCount >= ctx.AliveEnemies && ctx.RevivingEnemies == 0)
        {
            if (strat.CardPlayTargetUnsatisfied
                && !(info.IsCardPlayTarget
                    && policy.WouldCardPlaySatisfyCardPlayTargets(in s, def.CardId)))
            {
                return -100;
            }

            if (!strat.Active)
                return 1_000_000 + estTotalDmg * 10 - energyCost;

            if (isFatalFinisher
                && HasFatalEligibleKillTarget(in s, rules, effTarget, targetSlot, enemyHp, enemyBlock, enemyVuln, estPerHit, estHits))
            {
                return 1_500_000 + estTotalDmg * 10 - energyCost;
            }

            if (isPlayableGrowth && (!strat.HoldLastEnemyLethal || !strat.RelicUnsatisfied))
                return 1_400_000 + estTotalDmg * 10 - energyCost;

            if (advancesRelic && strat.RelicDistance <= 1 && !strat.PureGrowthUnsatisfied)
                return 1_300_000 + estTotalDmg * 10 - energyCost;

            if (strat.HoldLastEnemyLethal)
                return -100;

            return 1_000_000 + estTotalDmg * 10 - energyCost;
        }

        if (info.IsCardPlayTarget)
            return 1_600_000 - energyCost * 10;

        // Avoid committing suicide via self-HP loss cards unless lethal.
        if (hasSelfHpLoss && s.Player.CurrentHp <= 3)
            return -500;

        if (strat.Active && !lethalThreat)
        {
            // Playable non-lethal growth cards (Alchemize, Royalties, ForbiddenGrimoire, MadScience(Improvement),
            // deck-backed GeneticAlgorithm/Goopy/TheScythe, ShowOff) rank ABOVE non-Fatal last-enemy lethal (1_200_000).
            if (isPlayableGrowth)
            {
                bool safePlay = ctx.UnblockedIncoming == 0
                    || (strat.HasLethalInHand && (s.Energy > energyCost || ctx.UnblockedIncoming <= Math.Max(0, cardGrowthBudget)));
                if (safePlay)
                {
                    int tieBoost = (energyCost == 0 && starCost == 0) || def.CardId == HotCustomCardId.ShowOff ? 50 : 0;
                    return 1_200_000 + tieBoost - energyCost * 100;
                }
            }

            // Safe relic counter-advancing cards rank above non-target last-enemy lethal (1_150_000).
            if (advancesRelic)
            {
                bool safeCounterPlay = ctx.UnblockedIncoming == 0
                    || (strat.HasLethalInHand && (s.Energy > energyCost || ctx.UnblockedIncoming <= strat.RemainingStrategyBudget));
                if (safeCounterPlay)
                    return 1_150_000 - energyCost * 100;
            }
        }

        int prio = 50;

        if (strat.Active)
        {
            if (isPlayableGrowth && !lethalThreat)
                prio += 1_800 + Math.Max(0, cardGrowthBudget) * 160;
            if (isFatalFinisher)
            {
                if (killsCount > 0
                    && HasFatalEligibleKillTarget(in s, rules, effTarget, targetSlot, enemyHp, enemyBlock, enemyVuln, estPerHit, estHits))
                {
                    prio += 25_000 + Math.Max(0, cardGrowthBudget) * 200;
                }
                else if (killsCount == 0)
                {
                    prio -= 300;
                }
            }
            if (advancesRelic && !lethalThreat)
                prio += 650;
        }

        // Under SlothPower with only 1 card play left this turn, pure draw/energy accelerators yield zero immediate payoff.
        if (ctx.SlothPlaysRemaining <= 1
            && (hasDraw || hasEnergyOrStarGain)
            && !hasAttackOp
            && !hasBlockOp
            && def.Type != CardType.Power
            && !hasHeal
            && !hasEngineOp
            && !hasEnemyDebuff
            && !hasSelfBuff
            && !upgradesHand
            && !isPlayableGrowth
            && !advancesRelic)
        {
            return -200;
        }

        // Free resource / draw accelerators run early so the pilot sees the full hand & energy pool,
        // unless card plays are tightly capped by SlothPower.
        bool slothCapped = ctx.SlothPlaysRemaining <= 3;
        if (energyCost == 0 && starCost == 0 && !(info.IsCostsX && s.Energy == 0))
        {
            if (hasEnergyOrStarGain)
                prio += (slothCapped && s.Energy >= 2) ? 150 : 2_400;
            else if (hasDraw && !hasSelfHpLoss)
                prio += slothCapped ? 300 : 1_800;
            else if (def.Type == CardType.Power)
                prio += 2_200;
            else if (!slothCapped)
                prio += 250;
        }
        else if (hasEnergyOrStarGain && energyCost <= 1 && !(slothCapped && s.Energy >= 2))
        {
            prio += 1_300;
        }

        // Kill & threat-removal credit (killing an attacking enemy prevents its entire incoming damage!).
        if (killsCount > 0)
        {
            prio += killsCount * 1_600;
            if (killedIncoming > 0)
                prio += Math.Min(killedIncoming, ctx.UnblockedIncoming + 10) * (lethalThreat ? 260 : 140);
        }

        // Generic draw-before-hand-upgrade ordering: play affordable draw before hand-wide upgrade so
        // newly drawn cards receive the upgrade too; once no affordable draw remains, play the upgrade
        // before ordinary attacks/skills.
        if (upgradeCtx.Active && !lethalThreat)
        {
            if (hasDraw
                && ctx.SlothPlaysRemaining > 1
                && !hasSelfHpLoss
                && !upgradesHand
                && s.HandCount < rolloutMaxHand
                && (s.DrawCount + s.DiscardCount) > 0
                && energyCost + upgradeCtx.MinEnergyCost <= s.Energy
                && starCost + upgradeCtx.MinStarCost <= s.Stars)
            {
                prio += 1_000;
            }
            else if (upgradesHand)
            {
                if (upgradeCtx.HasAffordableDraw)
                    prio -= 350;
                else if (upgradeCtx.HasUpgradableTarget)
                    prio += 650;
            }
        }

        // Healing when wounded
        if (hasHeal && missingHp > 0)
            prio += Math.Min(missingHp, 20) * 35;

        int usefulBlock = ctx.UnblockedIncoming > 0 ? Math.Min(estBlock, ctx.UnblockedIncoming) : 0;
        bool preserveLiveThief = policy.TheftPolicy == SolverTheftPolicy.PreserveResources && ctx.HasLiveEscapingThief;
        bool targetsLiveThief = preserveLiveThief
            && (effTarget == TargetType.AllEnemies
                || (effTarget == TargetType.AnyEnemy
                    && (uint)targetSlot < HotLimits.MaxEnemies
                    && (ctx.LiveThiefMask & (1 << targetSlot)) != 0));
        bool targetsFlutterHopper = preserveLiveThief
            && ctx.LiveHopperFlutterMask != 0
            && (effTarget == TargetType.AllEnemies
                || (effTarget == TargetType.AnyEnemy
                    && (uint)targetSlot < HotLimits.MaxEnemies
                    && (ctx.LiveHopperFlutterMask & (1 << targetSlot)) != 0));

        // SteamPhase == 1 (ABOUT_TO_BLOW_MOVE): prepare carryover defense (Blur/Barricade/BlockNextTurn/Buffer/Intangible),
        // stacked block once excess block is preserved, and Weak (>1 turns) for next turn's EXPLODE_MOVE.
        if (ctx.SteamNextTurnThreat > 0 && !lethalThreat)
        {
            bool steamLethalNextTurn = ctx.SteamNextTurnThreat >= s.Player.CurrentHp;
            if (hasCarryoverDefense)
                prio += steamLethalNextTurn ? 2_200 : 1_400;
            if (ctx.PreservesExcessBlock && estBlock > 0)
            {
                int usefulSteamBlock = Math.Min(estBlock, ctx.SteamNextTurnThreat);
                prio += usefulSteamBlock * (steamLethalNextTurn ? 200 : 120) + 350;
            }
            if (appliesWeak
                && ctx.SteamPhase1NeedsWeakMask != 0
                && (effTarget == TargetType.AllEnemies
                    || (effTarget == TargetType.AnyEnemy
                        && (uint)targetSlot < HotLimits.MaxEnemies
                        && (ctx.SteamPhase1NeedsWeakMask & (1 << targetSlot)) != 0)))
            {
                prio += steamLethalNextTurn ? 1_500 : 900;
            }
            if (!ctx.PreservesExcessBlock && ctx.UnblockedIncoming == 0 && isPureBlockCard && !hasCarryoverDefense)
                prio -= 80;
        }

        if (pilot == RolloutPilotKind.DefensiveTempo)
        {
            // Pilot A (Defensive / Tempo): block lethal or critical (<25% MaxHp) incoming first,
            // otherwise scale Power priority by catalog SetupWeight so scaling engines get played!
            // Under PreserveResources with a live escaping thief, trade non-lethal HP aggressively
            // to kill the thief before escape while keeping full lethal/desperate survival guards.
            int postHitHp = s.Player.CurrentHp - ctx.UnblockedIncoming;
            bool criticalDanger = lethalThreat
                || (ctx.UnblockedIncoming > 0 && postHitHp * 4 < Math.Max(1, s.Player.MaxHp));
            bool thiefRaceOffense = preserveLiveThief
                && !lethalThreat
                && !(ctx.UnblockedIncoming > 0 && postHitHp <= Math.Max(4, s.Player.MaxHp / 8));
            int steamHpFloor = aggressiveSteamRace
                ? Math.Max(5, s.Player.MaxHp / 10)
                : Math.Max(8, s.Player.MaxHp / 5);
            bool steamRaceOffense = !thiefRaceOffense
                && ctx.SteamPhase0Mask != 0
                && !lethalThreat
                && postHitHp > steamHpFloor
                && (aggressiveSteamRace
                    || ctx.EscalatingSteamThreat * 2 >= s.Player.CurrentHp
                    || postHitHp * 2 >= s.Player.MaxHp);

            if (ctx.UnblockedIncoming > 0)
            {
                if (usefulBlock > 0)
                {
                    if (thiefRaceOffense)
                        prio += usefulBlock * 25 + 60;
                    else if (steamRaceOffense)
                        prio += aggressiveSteamRace ? (usefulBlock * 35 + 80) : (usefulBlock * 55 + 140);
                    else
                        prio += usefulBlock * (lethalThreat ? 260 : criticalDanger ? 185 : 135) + 450;
                }
                else if (estBlock > 0)
                {
                    prio += estBlock * 15;
                }

                if (hasEnemyDebuff)
                {
                    bool targetsAttacker = (uint)targetSlot < HotLimits.MaxEnemies && enemyIncoming[targetSlot] > 0;
                    prio += (targetsAttacker || effTarget == TargetType.AllEnemies) ? 420 : 180;
                    if (appliesWeak)
                    {
                        int targetIncoming = effTarget == TargetType.AllEnemies
                            ? ctx.UnblockedIncoming
                            : ((uint)targetSlot < HotLimits.MaxEnemies ? enemyIncoming[targetSlot] : 0);
                        int weakMitigation = Math.Min(ctx.UnblockedIncoming, Math.Max(0, targetIncoming / 4));
                        if (weakMitigation > 0)
                            prio += weakMitigation * (lethalThreat ? 220 : thiefRaceOffense ? 40 : steamRaceOffense ? (aggressiveSteamRace ? 55 : 75) : 120);
                    }
                }
            }
            else
            {
                if (estBlock > 0)
                {
                    // Already fully blocked: small credit only (or higher if excess block is preserved).
                    prio += Math.Min(estBlock, 15) * (ctx.PreservesExcessBlock ? 28 : 6);
                }
                if (hasEnemyDebuff)
                    prio += 180;
            }

            // Non-lethal CostsX attacks drain all remaining energy; score them by per-energy damage
            // so they do not jump ahead of Defends, Powers, Draw, or Setup cards and strand the hand.
            int prioDmgA = (info.IsCostsX && info.EffectiveX > 1)
                ? estTotalDmg / info.EffectiveX
                : estTotalDmg;
            if (prioDmgA > 0)
                prio += prioDmgA * (thiefRaceOffense ? 135 : steamRaceOffense ? (aggressiveSteamRace ? 145 : 115) : 45);

            if (thiefRaceOffense && hasAttackOp && targetsLiveThief)
            {
                prio += 600;
                if (targetsFlutterHopper)
                    prio += estHits * 150;
            }

            if (def.Type == CardType.Power)
            {
                int powerWeight = Math.Clamp(effectiveSetupWeight > 0 ? effectiveSetupWeight : 12, 0, 50);
                if (ctx.UnblockedIncoming == 0)
                    prio += 720 + powerWeight * 24;
                else if (!criticalDanger)
                    prio += 360 + powerWeight * 16;
                else if (!lethalThreat)
                    prio += 200 + powerWeight * 8;
                else
                    prio += 80;
            }

            if (hasDraw)
                prio += 320;
            if (hasEngineOp)
                prio += 340;
            if (hasSelfBuff)
                prio += 280;

            // Spend available energy productively when threat is covered (never inflate energy-draining CostsX).
            if (ctx.UnblockedIncoming == 0 && energyCost > 0
                && !info.IsCostsX
                && !policy.HasIceCream
                && !(policy.HasPaelsTears && s.Energy <= energyCost))
            {
                prio += energyCost * 90;
            }

            // Target tie-breaker for AnyEnemy attacks: focus escaping thieves first under PreserveResources
            // (strictly gated off under lethalThreat so survival always dominates), then lowest HP & attackers.
            if (effTarget == TargetType.AnyEnemy && (uint)targetSlot < HotLimits.MaxEnemies
                && (enemyHp[targetSlot] > 0 || (hasEnemyDebuff && enemyIncoming[targetSlot] > 0)))
            {
                if (!lethalThreat && targetsLiveThief)
                    prio += 400;
                if (enemyHp[targetSlot] > 0)
                    prio += Math.Max(0, 200 - Math.Min(enemyHp[targetSlot], 200));
                if (enemyIncoming[targetSlot] > 0)
                    prio += 60;
            }
        }
        else
        {
            // Pilot B (Setup-First): play Powers and scaling/engine Skills before Attacks, while still
            // guarding against immediate lethal hits and spending remaining energy productively.
            if (lethalThreat && usefulBlock > 0)
                prio += usefulBlock * 240 + 1_200;

            if (def.Type == CardType.Power)
                prio += 1_550 + Math.Clamp(effectiveSetupWeight, 0, 50) * 25;

            if (hasEngineOp)
                prio += 950;
            if (hasSelfBuff)
                prio += 900;
            if (hasDraw)
                prio += 820;
            if (hasEnemyDebuff)
                prio += 800;

            if (ctx.UnblockedIncoming > 0 && usefulBlock > 0 && !lethalThreat)
                prio += usefulBlock * 70 + 220;

            int prioDmgB = (info.IsCostsX && info.EffectiveX > 1)
                ? estTotalDmg / info.EffectiveX
                : estTotalDmg;
            if (prioDmgB > 0)
            {
                bool thiefOffenseB = preserveLiveThief && !lethalThreat;
                prio += prioDmgB * (thiefOffenseB ? 55 : 32);
                if (thiefOffenseB && hasAttackOp && targetsLiveThief)
                {
                    prio += 350;
                    if (targetsFlutterHopper)
                        prio += estHits * 100;
                }
                // Natural non-hardcoded retention awareness: when a Retained Attack is NOT lethal right now
                // and other non-retained plays or active scaling exist, let Setup-First defer it to cook!
                if (isRetained && killsCount == 0 && (hasNonRetainedCardOption || ctx.HasActiveScaling))
                    prio -= 420;
            }

            // Target tie-breaker: debuffs prefer highest HP enemy; attacks focus escaping thieves (non-lethal only) then lowest HP enemy.
            if (effTarget == TargetType.AnyEnemy && (uint)targetSlot < HotLimits.MaxEnemies && enemyHp[targetSlot] > 0)
            {
                if (hasEnemyDebuff && !hasAttackOp)
                    prio += Math.Min(enemyHp[targetSlot], 250);
                else
                {
                    if (!lethalThreat && targetsLiveThief)
                        prio += 300;
                    prio += Math.Max(0, 200 - Math.Min(enemyHp[targetSlot], 200));
                }
            }

            // PaelsTears energy-preservation pilot: avoid spending down to 0 energy (losing +2 next turn)
            // on non-lethal, non-defensive, non-engine plays; Pilot A still explores full spend.
            if (policy.HasPaelsTears
                && energyCost > 0
                && s.Energy - energyCost == 0
                && !lethalThreat
                && killsCount == 0
                && usefulBlock == 0
                && !(ctx.PreservesExcessBlock && estBlock > 0)
                && def.Type != CardType.Power
                && !hasEngineOp
                && !hasSelfBuff
                && !(ctx.UnblockedIncoming > 0 && appliesWeak)
                && !hasDraw
                && !hasEnergyOrStarGain
                && !hasHeal
                && !upgradesHand
                && !isPlayableGrowth
                && !advancesRelic)
            {
                prio -= 650;
            }

            // IceCream energy-banking pilot: on safe turns when live deck holds high-cost or X-cost payoffs,
            // conserve energy instead of burning it on low-efficiency basic attacks.
            if (policy.HasIceCream
                && ctx.UnblockedIncoming == 0
                && !lethalThreat
                && s.Energy < 8
                && ctx.HasHighCostOrXCardInLiveDeck
                && energyCost > 0
                && !info.IsCostsX
                && killsCount == 0
                && !(ctx.PreservesExcessBlock && estBlock > 0)
                && def.Type != CardType.Power
                && !hasEngineOp
                && !hasSelfBuff
                && !hasEnemyDebuff
                && !hasDraw
                && !hasEnergyOrStarGain
                && !hasHeal
                && !upgradesHand
                && !isPlayableGrowth
                && !advancesRelic
                && estTotalDmg < energyCost * 8)
            {
                prio -= 550 * energyCost;
            }
        }

        if (hasSelfHpLoss && !lethalThreat)
            prio -= 180;

        return prio;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RequiresForcedPilotB(ushort parentPotionMask, HotRules rules, in HotSearchPolicy policy)
    {
        ushort missingForced = (ushort)(policy.ForcedPotionSlotMask & ~parentPotionMask);
        return missingForced != 0 && CanInjectAllForcedPotions(missingForced, rules, in policy);
    }

    private static bool CanInjectAllForcedPotions(ushort missing, HotRules rules, in HotSearchPolicy policy)
    {
        uint slots = missing;
        while (slots != 0)
        {
            int slot = System.Numerics.BitOperations.TrailingZeroCount(slots);
            slots &= slots - 1;
            HotCustomPotionId id = HotPotionPolicy.ResolvePotionId(rules.Potions[policy.ForcedRootPotionDefs[slot]]);
            if (id is not (HotCustomPotionId.BlockPotion or HotCustomPotionId.LuckyTonic
                or HotCustomPotionId.WeakPotion or HotCustomPotionId.GamblersBrew))
                return false;
        }
        return true;
    }

    private static bool TryInjectForcedTrace(
        HotRolloutWorkspace ws, in HotSearchNode parent, HotRules rules, in HotSearchPolicy policy,
        ushort missing, HotRolloutTraceStep[] steps, HotChoiceSelection[] choices, int stepCount,
        ref int attempts, out int injectedCount)
    {
        injectedCount = 0;
        ws.InjectedCold = null;
        if (stepCount <= 0 || stepCount + System.Numerics.BitOperations.PopCount((uint)missing) > MaxTotalRolloutSteps)
            return false;

        for (int point = stepCount - 1; point >= 0 && attempts < MaxForcedTraceAttempts; point--)
        {
            int variants = 1;
            for (int variant = 0; variant < variants && attempts < MaxForcedTraceAttempts; variant++)
            {
                attempts++;
                try
                {
                    if (TryReplayForcedTrace(ws, in parent, rules, in policy, missing, steps, choices, stepCount,
                            point, variant, ref variants, out injectedCount))
                        return true;
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityDrops++;
                }
            }
        }
        return false;
    }

    private static bool TryReplayForcedTrace(
        HotRolloutWorkspace ws, in HotSearchNode parent, HotRules rules, in HotSearchPolicy policy,
        ushort missing, HotRolloutTraceStep[] steps, HotChoiceSelection[] choices, int stepCount,
        int point, int variant, ref int variants, out int appended)
    {
        appended = 0;
        int choiceUsed = 0;
        int actionsThisTurn = parent.ActionsThisTurn;
        CombatHotState.CopyLiveFrom(in ws.BaseState, ref ws.RolloutState);
        HotColdSidecar? cold = parent.Cold;
        Span<int> targets = stackalloc int[HotLimits.MaxEnemies];
        for (int i = 0; i < stepCount; i++)
        {
            ref CombatHotState state = ref ws.RolloutState;
            if (i == point)
            {
                int targetCount = 0;
                for (int e = 0; e < state.EnemyCount; e++)
                {
                    if (HotCombatEngine.IsValidEnemyTarget(in state, e))
                        targets[targetCount++] = e;
                }

                long stride = 1;
                uint slots = missing;
                while (slots != 0)
                {
                    int slot = System.Numerics.BitOperations.TrailingZeroCount(slots);
                    slots &= slots - 1;
                    if (HotPotionPolicy.ResolvePotionId(rules.Potions[policy.ForcedRootPotionDefs[slot]]) == HotCustomPotionId.WeakPotion)
                        stride *= Math.Max(1, targetCount);
                }
                variants = (int)Math.Min(MaxForcedTraceAttempts, stride);

                slots = missing;
                while (slots != 0)
                {
                    int slot = System.Numerics.BitOperations.TrailingZeroCount(slots);
                    slots &= slots - 1;
                    ushort defId = policy.ForcedRootPotionDefs[slot];
                    if (state.Potions[slot] != defId || (state.CombatGeneratedPotionMask & (1 << slot)) != 0)
                        return false;
                    HotCustomPotionId id = HotPotionPolicy.ResolvePotionId(rules.Potions[defId]);
                    int target = -1;
                    if (id == HotCustomPotionId.WeakPotion)
                    {
                        if (targetCount == 0)
                            return false;
                        stride /= targetCount;
                        target = targets[(int)((variant / stride) % targetCount)];
                    }

                    HotAction use = HotAction.UsePotion(slot, target);
                    if (actionsThisTurn >= HotBeamRetention.MaxActionsPerTurn
                        || !HotCombatEngine.CanUsePotion(in state, rules, slot, target))
                        return false;

                    HotStatePacker.CanonicalizeForPack(ref state, ref cold);
                    HotParallelExpander.AssignDeterministicCardUids(ref state);
                    CombatHotState.CopyLiveFrom(in state, ref ws.PreStepState);
                    HotColdSidecar? beforeCold = cold;
                    ws.WaveSteps++;
                    HotStepResult used = HotCombatEngine.Step(ref state, ref cold, rules, ws.Scratch, use, default);
                    int picked = 0;
                    if (used.NeedsChoice)
                    {
                        if (id != HotCustomPotionId.GamblersBrew || ws.Scratch.PendingChoiceKind != HotChoiceKind.HandCard
                            || ws.Scratch.PendingChoiceMin != 0 || choiceUsed >= ws.InjectedChoices.Length)
                            return false;
                        int optionCount = HotCombatEngine.EnumerateChoiceOptions(
                            in state, cold, rules, ws.Scratch, ws.ChoiceOptBuf, policy.NeverPlayCardDefIds);
                        int none = 0;
                        while (none < optionCount && ws.ChoiceOptBuf[none].Kind != HotChoiceKind.None)
                            none++;
                        if (none == optionCount)
                            return false;
                        ws.InjectedChoices[choiceUsed] = ws.ChoiceOptBuf[none];
                        CombatHotState.CopyLiveFrom(in ws.PreStepState, ref state);
                        cold = beforeCold;
                        ws.WaveSteps++;
                        used = HotCombatEngine.Step(ref state, ref cold, rules, ws.Scratch, use,
                            ws.InjectedChoices.AsSpan(choiceUsed, 1));
                        picked = 1;
                    }
                    if (!used.Executed || used.NeedsChoice || !policy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                        return false;

                    ws.InjectedSteps[appended++] = new HotRolloutTraceStep
                    {
                        Action = use, ChoiceOffset = choiceUsed, ChoiceCount = (byte)picked,
                    };
                    choiceUsed += picked;
                    actionsThisTurn++;
                    if (state.TerminalOutcome != HotCombatOutcome.Ongoing)
                    {
                        bool won = slots == 0 && state.TerminalOutcome == HotCombatOutcome.Victory
                            && (!policy.HasCardPlayTargets || policy.AreCardPlayTargetsSatisfied(in state))
                            && parent.ExplicitPotionCount + System.Numerics.BitOperations.PopCount((uint)missing)
                                >= policy.MinimumRequiredPotionUses;
                        if (won)
                            ws.InjectedCold = cold;
                        return won;
                    }
                }
            }

            HotRolloutTraceStep step = steps[i];
            if (choiceUsed + step.ChoiceCount > ws.InjectedChoices.Length || actionsThisTurn >= HotBeamRetention.MaxActionsPerTurn)
                return false;
            HotStatePacker.CanonicalizeForPack(ref state, ref cold);
            HotParallelExpander.AssignDeterministicCardUids(ref state);
            if (!TryRebindTraceAction(in state, in step, out HotAction action))
                return false;
            ReadOnlySpan<HotChoiceSelection> selected = step.ChoiceCount > 0
                ? choices.AsSpan(step.ChoiceOffset, step.ChoiceCount) : default;
            int turn = state.PlayerTurnNumber;
            ws.WaveSteps++;
            HotStepResult replayed = HotCombatEngine.Step(ref state, ref cold, rules, ws.Scratch, action, selected);
            if (!replayed.Executed || replayed.NeedsChoice || ws.Scratch.ChoiceCursor != selected.Length
                || !policy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                return false;
            selected.CopyTo(ws.InjectedChoices.AsSpan(choiceUsed));
            step.Action = action;
            step.ChoiceOffset = choiceUsed;
            choiceUsed += step.ChoiceCount;
            ws.InjectedSteps[appended++] = step;
            actionsThisTurn = action.Kind == HotActionKind.EndTurn || turn != state.PlayerTurnNumber ? 0 : actionsThisTurn + 1;

            if (state.TerminalOutcome != HotCombatOutcome.Ongoing)
            {
                bool won = i >= point && state.TerminalOutcome == HotCombatOutcome.Victory
                    && (!policy.HasCardPlayTargets || policy.AreCardPlayTargetsSatisfied(in state))
                    && parent.ExplicitPotionCount + System.Numerics.BitOperations.PopCount((uint)missing)
                        >= policy.MinimumRequiredPotionUses;
                if (won)
                    ws.InjectedCold = cold;
                return won;
            }
        }
        return false;
    }

    private static bool TryRebindTraceAction(in CombatHotState state, in HotRolloutTraceStep step, out HotAction action)
    {
        action = step.Action;
        if (action.Kind != HotActionKind.PlayCard)
            return true;

        int hand = 0;
        while (hand < state.HandCount
            && (state.Cards[hand].CardUid != step.CardUid || state.Cards[hand].CardDefId != step.CardDefId))
            hand++;
        if (hand == state.HandCount)
            return false;

        int target = action.TargetEnemySlot;
        if (target >= 0 && step.TargetCombatId != 0)
        {
            target = 0;
            while (target < state.EnemyCount && state.Enemies[target].Vital.CombatId != step.TargetCombatId)
                target++;
            if (target == state.EnemyCount)
                return false;
        }
        action = HotAction.PlayCard(hand, target);
        return true;
    }

    private bool TryPromoteRolloutVictory(
        int parentNodeId,
        HotRolloutWorkspace ownerWs,
        int stepStart,
        int stepCount,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        List<int> victoriesOut)
    {
        if (stepCount <= 0 || stepCount > MaxTotalRolloutSteps)
            return false;

        ref readonly HotSearchNode parentNode = ref nodeArena.GetRef(parentNodeId);
        if (parentNode.IsTerminal || parentNode.StateHandle.Length <= 0)
            return false;

        HotStatePacker.Unpack(mainStateArena.GetSpan(parentNode.StateHandle), ref _commitState);
        HotColdSidecar? cold = parentNode.Cold;

        ushort curActionCount = parentNode.ActionCount;
        byte curPotionCount = parentNode.PotionCount;
        byte curExplicitCount = parentNode.ExplicitPotionCount;
        ushort curPotionMask = parentNode.PotionMask;
        byte curActionsThisTurn = parentNode.ActionsThisTurn;
        int curTurn = parentNode.Turn;

        int builtCount = 0;

        try
        {
            for (int k = 0; k < stepCount; k++)
            {
                HotRolloutTraceStep step = ownerWs.PromotedSteps[stepStart + k];
                ReadOnlySpan<HotChoiceSelection> choices = step.ChoiceCount > 0
                    ? ownerWs.PromotedChoices.AsSpan(step.ChoiceOffset, step.ChoiceCount)
                    : ReadOnlySpan<HotChoiceSelection>.Empty;

                // Exact match with HotPlanMaterializer.cs:115-116!
                HotStatePacker.CanonicalizeForPack(ref _commitState, ref cold);
                HotParallelExpander.AssignDeterministicCardUids(ref _commitState);

                int beforeFilledPotions = CountFilledPotions(in _commitState);
                bool explicitUse = step.Action.Kind == HotActionKind.UsePotion;
                if (explicitUse)
                {
                    int slot = step.Action.SlotOrHandIdx;
                    ushort bit = (ushort)(1 << slot);
                    if ((policy.ForcedPotionSlotMask & ~curPotionMask & bit) == 0
                        || (_commitState.CombatGeneratedPotionMask & bit) != 0
                        || _commitState.Potions[slot] != policy.ForcedRootPotionDefs[slot])
                        return false;
                    curExplicitCount++;
                    curPotionMask |= bit;
                }
                HotStepResult res = HotCombatEngine.Step(
                    ref _commitState,
                    ref cold,
                    rules,
                    _commitScratch,
                    step.Action,
                    choices);

                if (!res.Executed || res.NeedsChoice)
                    return false;

                if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                    && !policy.AllowsBrightestFlame(_commitState.BrightestFlameMaxHpSpent))
                {
                    return false;
                }

                int afterFilledPotions = CountFilledPotions(in _commitState);
                byte potionDelta = beforeFilledPotions > afterFilledPotions
                    ? (byte)(beforeFilledPotions - afterFilledPotions)
                    : (byte)0;
                curPotionCount = (byte)Math.Min(byte.MaxValue, curPotionCount + Math.Max(explicitUse ? 1 : 0, (int)potionDelta));
                curActionCount = (ushort)Math.Min(ushort.MaxValue, curActionCount + 1);

                bool isLast = k == stepCount - 1;
                bool endedTurn = step.Action.Kind == HotActionKind.EndTurn || _commitState.PlayerTurnNumber > curTurn;
                curActionsThisTurn = (endedTurn || step.Action.Kind == HotActionKind.TurnSetup)
                    ? (byte)0
                    : (byte)Math.Min(byte.MaxValue, curActionsThisTurn + 1);

                _stagedPromoteChoiceStarts[builtCount] = step.ChoiceOffset;
                _stagedPromoteChoiceCounts[builtCount] = step.ChoiceCount;

                if (!isLast)
                {
                    if (_commitState.TerminalOutcome != HotCombatOutcome.Ongoing)
                    {
                        // Reached terminal earlier than recorded length — check if clean Victory right here.
                        isLast = true;
                    }
                }

                if (isLast)
                {
                    HotFastSummary summary = HotEvaluator.ExtractStage1(in _commitState, in policy);
                    // Strict Victory verification (#287): NEVER promote EventDefeat or non-Victory!
                    if (!summary.IsVictory
                        || _commitState.TerminalOutcome != HotCombatOutcome.Victory
                        || (_commitState.CombatFlags & HotCombatFlags.BattlewornDummyTimedOut) != 0
                        || (policy.HasCardPlayTargets && !summary.AllCardPlayTargetsSatisfied))
                    {
                        return false;
                    }

                    int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                        parentNode.PotionStrategicCost,
                        parentNode.OptionalPaidPotionCount,
                        in policy);

                    HotEvaluator.EvaluateState(
                        in _commitState,
                        cold,
                        rules,
                        in policy,
                        in evalLookup,
                        in summary,
                        netPotionCostCenti,
                        curActionCount,
                        evalMode,
                        out HotEvalFeatures eval);

                    HotNodeFlags flags = HotNodeFlags.IsTerminal | HotNodeFlags.RolloutPromoted;
                    if (endedTurn) flags |= HotNodeFlags.EndedTurn;
                    if (step.ChoiceCount > 0) flags |= HotNodeFlags.HasChoice;
                    if (summary.DeathSaveUseCount > 0) flags |= HotNodeFlags.HasDeathSave;
                    if (summary.ForfeitsGold) flags |= HotNodeFlags.ForfeitsGold;
                    if (eval.HasTheftEscaped || summary.ForfeitsGold) flags |= HotNodeFlags.TheftEscaped;
                    if (summary.AllGrowthTargetsSatisfied) flags |= HotNodeFlags.AllGrowthTargetsSatisfied;
                    if (summary.AllRelicTargetsSatisfied) flags |= HotNodeFlags.AllRelicTargetsSatisfied;

                    _stagedPromoteNodes[builtCount++] = new HotSearchNode
                    {
                        Hash = default,
                        Score = eval.Score,
                        RolloutScore = eval.Score,
                        Cold = null,
                        StateHandle = default,
                        ParentId = -1, // linked during commit below
                        ChoiceOffset = -1,
                        HpLost = summary.HpLost,
                        HpRecovered = summary.HpRecovered,
                        PlayerHp = summary.PlayerHp,
                        EnemyHp = summary.EnemyHpSum,
                        EnemyDistSig = eval.EnemyDistSig,
                        DeckStructSig = eval.DeckStructSig,
                        SetupScore = eval.SetupScore,
                        BoardInvestment = eval.BoardInvestment,
                        MaxDarkEvoke = eval.MaxDarkEvoke,
                        TotalPoisonAndDoom = eval.TotalPoisonAndDoom,
                        PlayerMaxHpDelta = (short)Math.Clamp(policy.InitialPlayerMaxHp - summary.PlayerMaxHp, short.MinValue, short.MaxValue),
                        PlayerBlock = (short)Math.Clamp(summary.PlayerBlock, 0, short.MaxValue),
                        EffectiveDefense = eval.EffectiveDefense,
                        OptionalityScore = eval.OptionalityScore,
                        OutstandingStolen = (short)Math.Clamp(summary.OutstandingStolen, 0, short.MaxValue),
                        GrowthHpCredit = summary.GrowthHpCredit,
                        PotionInventoryCreditHp = summary.PotionInventoryCreditHp,
                        RelicHpCredit = summary.RelicHpCredit,
                        RelicHealingHpCredit = summary.RelicHealingHpCredit,
                        RelicSatisfiedMask = summary.RelicSatisfiedMask,
                        RelicDistance = summary.RelicDistance,
                        RelicSatisfiedPriority = summary.RelicSatisfiedPriority,
                        FeedCount = summary.FeedCount,
                        CardPlayTargetProgress = summary.CardPlayTargetProgress,
                        CardPlayTargetSum = summary.CardPlayTargetSum,
                        AllCardPlayTargetsSatisfied = summary.AllCardPlayTargetsSatisfied,
                        CardPlayTargetsActive = policy.HasCardPlayTargets,
                        PotionStrategicCost = parentNode.PotionStrategicCost,
                        DeathSaveHpRestored = (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
                        PotionMask = curPotionMask,
                        ActionCount = curActionCount,
                        GrowthRewardCount = (ushort)Math.Clamp(summary.GrowthRewardCount, 0, ushort.MaxValue),
                        Flags = flags,
                        Action = step.Action,
                        ChoiceCount = step.ChoiceCount,
                        PotionCount = curPotionCount,
                        ExplicitPotionCount = curExplicitCount,
                        OptionalPaidPotionCount = parentNode.OptionalPaidPotionCount,
                        AmbergrisCount = parentNode.AmbergrisCount,
                        AlchemizeCount = summary.AlchemizeCount,
                        EmptyPotionSlots = summary.EmptyPotionSlots,
                        Energy = (byte)Math.Clamp(summary.Energy, 0, byte.MaxValue),
                        Turn = (byte)Math.Clamp(summary.Turn, 0, byte.MaxValue),
                        ActionsThisTurn = curActionsThisTurn,
                        AliveEnemyCount = summary.AliveEnemyCount,
                        RevivingEnemyCount = summary.RevivingEnemyCount,
                        PlayableHandCount = eval.PlayableHandCount,
                        DeathSaveUseCount = summary.DeathSaveUseCount,
                        Outcome = HotCombatOutcome.Victory,
                    };
                    break;
                }

                HotNodeFlags midFlags = HotNodeFlags.RolloutPromoted;
                if (endedTurn) midFlags |= HotNodeFlags.EndedTurn;
                if (step.ChoiceCount > 0) midFlags |= HotNodeFlags.HasChoice;

                _stagedPromoteNodes[builtCount++] = new HotSearchNode
                {
                    ParentId = -1,
                    ChoiceOffset = -1,
                    ActionCount = curActionCount,
                    Flags = midFlags,
                    Action = step.Action,
                    ChoiceCount = step.ChoiceCount,
                    PotionMask = curPotionMask,
                    PotionStrategicCost = parentNode.PotionStrategicCost,
                    CardPlayTargetsActive = policy.HasCardPlayTargets,
                    PotionCount = curPotionCount,
                    ExplicitPotionCount = curExplicitCount,
                    OptionalPaidPotionCount = parentNode.OptionalPaidPotionCount,
                    AmbergrisCount = parentNode.AmbergrisCount,
                    Turn = (byte)Math.Clamp(_commitState.PlayerTurnNumber, 0, byte.MaxValue),
                    ActionsThisTurn = curActionsThisTurn,
                    Outcome = HotCombatOutcome.Ongoing,
                };

                curTurn = _commitState.PlayerTurnNumber;
            }
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }

        if (builtCount <= 0)
            return false;

        // Verify the final terminal node satisfies all hard potion constraints before touching nodeArena.
        HotRouteKey victoryKey = HotRouteQuality.Capture(in _stagedPromoteNodes[builtCount - 1], in policy);
        if (!victoryKey.Won || !victoryKey.Survives || !HotPotionPolicy.SatisfiesHardConstraints(in victoryKey, in policy))
            return false;

        // Pre-validate choice slice counts so TryAppendChoices cannot fail mid-chain.
        for (int i = 0; i < builtCount; i++)
        {
            if (_stagedPromoteChoiceCounts[i] > HotLimits.MaxChoicesPerAction)
                return false;
        }

        // All steps validated cleanly -> link and append the verified suffix chain into nodeArena!
        int linkParentId = parentNodeId;
        for (int i = 0; i < builtCount; i++)
        {
            HotSearchNode nodeToAdd = _stagedPromoteNodes[i];
            nodeToAdd.ParentId = linkParentId;

            byte cCount = _stagedPromoteChoiceCounts[i];
            if (cCount > 0)
            {
                if (!nodeArena.TryAppendChoices(
                        ownerWs.PromotedChoices.AsSpan(_stagedPromoteChoiceStarts[i], cCount),
                        out int choiceOffset))
                {
                    return false;
                }
                nodeToAdd.ChoiceOffset = choiceOffset;
            }

            linkParentId = nodeArena.AddNode(in nodeToAdd);
        }

        victoriesOut.Add(linkParentId);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountFilledPotions(in CombatHotState s)
    {
        int filled = 0;
        int slots = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        for (int i = 0; i < slots; i++)
        {
            if (s.Potions[i] != 0)
                filled++;
        }
        return filled;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EstimateEnemyIncomingDamageFast(
        in HotEnemy enemy,
        HotRules rules,
        int enemyStrength,
        bool enemyWeak,
        bool playerVulnerable,
        bool playerIntangible,
        in HotEvalLookup lookup)
    {
        if (enemy.SteamPhase == 2)
            return ScaleEnemyHitFast(enemy.AiRegs[1], enemyStrength, enemyWeak, playerVulnerable, playerIntangible, in lookup);
        if (enemy.SteamPhase == 1)
            return 0;

        if (enemy.MonsterDefId == 0 || enemy.CurrentMoveNode < 0)
            return 0;

        HotMonsterMachine? machine = rules.GetMonsterMachine(enemy.MonsterDefId);
        if (machine == null || enemy.CurrentMoveNode >= machine.Nodes.Length)
            return 0;

        HotMonsterNode node = machine.Nodes[enemy.CurrentMoveNode];
        int total = 0;
        int pressureBonus = enemy.AiRegs[0] != 0
            && string.Equals(node.MoveId, "PRESSURE_GUN_MOVE", StringComparison.Ordinal)
            ? enemy.AiRegs[0]
            : 0;

        if (node.Attacks.Length > 0)
        {
            for (int i = 0; i < node.Attacks.Length; i++)
            {
                HotMonsterAttack atk = node.Attacks[i];
                if (atk.Repeats == 0)
                    continue;
                total += ScaleEnemyHitFast(atk.BaseDamage + pressureBonus, enemyStrength, enemyWeak, playerVulnerable, playerIntangible, in lookup) * atk.Repeats;
            }
        }
        else if (node.Repeats > 0)
        {
            int hits = node.Repeats;
            if (enemy.MonsterDefId < rules.Monsters.Length
                && rules.Monsters[enemy.MonsterDefId].StateKind == HotMonsterStateKind.TestSubject
                && string.Equals(node.MoveId, "MULTI_CLAW_MOVE", StringComparison.Ordinal))
            {
                hits = Math.Max(1, rules.Monsters[enemy.MonsterDefId].TestSubjectBaseMultiClawCount + enemy.AiRegs[1]);
            }
            total += ScaleEnemyHitFast(node.BaseDamage + pressureBonus, enemyStrength, enemyWeak, playerVulnerable, playerIntangible, in lookup) * hits;
        }

        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScaleEnemyHitFast(
        int baseDamage,
        int enemyStrength,
        bool enemyWeak,
        bool playerVulnerable,
        bool playerIntangible,
        in HotEvalLookup lookup)
    {
        int dmg = baseDamage + enemyStrength;
        if (dmg <= 0)
            return 0;
        if (enemyWeak)
            dmg = lookup.HasPaperKrane ? (dmg * 60) / 100 : (dmg * 75) / 100;
        if (playerVulnerable)
            dmg = lookup.HasOddMushroom ? (dmg * 125) / 100 : (dmg * 150) / 100;
        if (playerIntangible && dmg > 1)
            dmg = 1;
        return Math.Max(0, dmg);
    }

    internal void PrepareBatch(int count)
    {
        int workers = _maxWorkers == 1 || count <= 2 ? 1 : Math.Min(_maxWorkers, count);
        PrepareBatch(count, workers);
        _workspaces[0].Prepare(2);
    }

    private void PrepareBatch(int count, int workers)
    {
        for (int w = 0; w < workers; w++)
            _workspaces[w].Prepare(count);
    }

    private void EvaluateWorker(int index)
    {
        HotRolloutWorkspace ws = _workspaces[index];
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        while (!_jobCancellation.IsCancellationRequested)
        {
            int i = Interlocked.Increment(ref _nextJobIndex) - 1;
            if (i >= _jobCount)
                break;
            EvaluateCandidate(ws, index, _jobRoots[i], _jobNodes, _jobStates, _jobRules,
                in _jobPolicy, _jobEvalPolicyFingerprint, _jobFullPolicyFingerprint, _rolloutCache, in _jobLookup, _jobMode, _jobHorizon, _jobRelaxRunEndingOngoingHp, out _results[i]);
        }
        ws.WaveAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }

    private void EnsureResultCapacity(int required)
    {
        if (required <= _results.Length)
            return;
        int next = _results.Length;
        while (next < required)
            next <<= 1;
        _results = new HotRolloutCandidateResult[next];
        _jobRoots = new int[next];
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsWorkers)
            _workers.Dispose();
        for (int i = 0; i < _workspaces.Length; i++)
            _workspaces[i].ResetWave();
    }
}
