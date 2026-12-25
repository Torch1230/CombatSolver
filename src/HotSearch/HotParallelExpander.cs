using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotSearch;

[StructLayout(LayoutKind.Sequential)]
internal struct HotStagedChild
{
    public HotStateHandle StagedHandle;
    public HotColdSidecar? Cold;
    public HotHash128 Hash;
    public ulong StructuralHash;
    public HotFastSummary Summary;
    public HotEvalFeatures Eval;
    public long RolloutScore;
    public int ChoiceOffset;
    public HotAction Action;
    public byte ChoiceCount;
    public int PotionCostDelta;
    public ushort PotionSlotBit;
    public byte PotionCountDelta;
    public byte ExplicitPotionDelta;
    public byte OptionalPaidCountDelta;
    public byte AmbergrisDelta;
    public HotNodeFlags Flags;
}

[InlineArray(HotLimits.MaxChoicesPerAction)]
internal struct HotChoiceInline
{
    private HotChoiceSelection _element0;
}

internal struct HotChoicePrefix
{
    public HotChoiceInline Selections;
    public ushort LastGroupSeq;
    public ushort LastChoiceUid;
    public HotChoiceGroupFlags LastGroupFlags;
    public byte Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ReadOnlySpan<HotChoiceSelection> AsSpan()
        => MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<HotChoiceInline, HotChoiceSelection>(ref Unsafe.AsRef(in Selections)),
            Count);
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotResolvedChoice
{
    public HotChoicePrefix Prefix;
    public HotStateHandle StagedHandle;
    public HotColdSidecar? Cold;
    public HotHash128 Hash;
    public ulong StructuralHash;
    public HotFastSummary Summary;
    public HotEvalFeatures Eval;
    public long LookaheadScore;
    public int LookaheadHpLost;
    public int LookaheadBoardInvestment;
    public int LookaheadSetupScore;
    public bool HasLookahead;
    public bool TookExtraTurn;
    public ushort HandCount;
    public ushort LookaheadRank;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotChoiceProbeCacheEntry
{
    public ulong KeyLo;
    public ulong KeyHi;
    public long BaseScore;
    public int HpLost;
    public int BoardInvestment;
    public int SetupScore;
    public int StrategyGoalHpCredit;
    public int StrategyGoalCount;
    public ushort StepsExecuted;
    public byte Meta;          // bit 7 = Occupied, bit 6 = RelaxRunEndingOngoingHp, bits 3..5 = evalMode (0..7), bits 0..2 = clampedTurns (0..4)
    public byte Flags;         // bit 0 = IsVictory, bit 1 = IsDefeat, bit 2 = IsEventDefeat, bit 3 = HasTheftLoss, bit 4 = SummaryIsVictory
    public byte DeathSaveUseCount;
    public byte LocalGen;
}

internal readonly record struct HotStandPatResult(
    bool Executed,
    HotFastSummary Summary,
    HotEvalFeatures Eval,
    int CachedNetPotionCostCenti,
    HotStateHandle CommittedHandle,
    HotColdSidecar? Cold,
    HotHash128 Hash,
    ulong StructuralHash,
    bool TookExtraTurn);

/// <summary>
/// Thread-private lock-free expansion workspace owning reusable <see cref="CombatHotState"/> buffers,
/// <see cref="HotExecScratch"/>, local <see cref="PackedStateArena"/> staging slab, and choice stack.
/// Zero heap allocations after warm-up; reset between waves.
/// </summary>
internal sealed class HotExpansionWorkspace : IDisposable
{
    private const int MaxStagedChildrenPerParent = 1024;
    private int _parentChildStart;
    private long _parentByteStart;
    internal const int MaxStagedBytesPerParent = 2 * 1024 * 1024;
    internal const int ChoiceLayerCapacity = 256;
    internal const int ChoiceResolvedCapacity = 160;
    internal const int TurnSetupChoiceLayerCapacity = 512;
    internal const int TurnSetupChoiceResolvedCapacity = 384;
    internal const int ChoiceTtSize = 1024;
    internal const int ChoiceTtMask = ChoiceTtSize - 1;
    internal const int LocalProbeCacheSize = 256;
    internal const int LocalProbeCacheMask = LocalProbeCacheSize - 1;
    internal const int MaxPendingForcedBoundsPerWave = 256;
    internal const int LocalForcedBoundTableSize = 256;
    internal const int LocalForcedBoundTableMask = LocalForcedBoundTableSize - 1;
    internal const int MaxPendingForcedBoundBytesPerWave = (256 * 1024) - HotLimits.MaxPackedStateBytes;

    public CombatHotState ParentState;
    public CombatHotState WorkingState;
    public CombatHotState EndTurnPrefixState;
    public CombatHotState ChoiceProbeState;
    public CombatHotState ChoiceProbePreStepState;
    public CombatHotState ForcedEndTurnBaseState;
    public CombatHotState ForcedEndTurnWorkState;
    public readonly HotExecScratch Scratch = new();
    public readonly HotExecScratch ChoiceProbeScratch = new();
    public readonly HotExecScratch ForcedEndTurnScratch = new();
    public readonly HotAction[] ActionBuf = new HotAction[256];
    public readonly HotAction[] ChoiceProbeActionBuf = new HotAction[128];
    public readonly HotChoiceSelection[] ChoiceOptBuf = new HotChoiceSelection[128];
    public readonly HotChoiceSelection[] ChoiceSubOptBuf = new HotChoiceSelection[128];
    public readonly HotChoiceSelection[] ChoiceProbeChoiceBuf = new HotChoiceSelection[128];
    public readonly HotChoicePrefix[] ChoiceLayerA = new HotChoicePrefix[TurnSetupChoiceLayerCapacity];
    public readonly HotChoicePrefix[] ChoiceLayerB = new HotChoicePrefix[TurnSetupChoiceLayerCapacity];
    public readonly HotResolvedChoice[] ChoiceResolved = new HotResolvedChoice[TurnSetupChoiceResolvedCapacity];
    public readonly HotHash128[] LocalChoiceTt = new HotHash128[ChoiceTtSize];
    public readonly byte[] LocalChoiceTtUsed = new byte[ChoiceTtSize];
    public readonly HotStateHandle[] LocalChoiceTtHandles = new HotStateHandle[ChoiceTtSize];
    public readonly HotColdSidecar?[] LocalChoiceTtColds = new HotColdSidecar?[ChoiceTtSize];
    public bool LocalChoiceTtHasCold;
    public readonly long[] MarginalScoreBuf = new long[128];
    public readonly int[] MarginalOrderBuf = new int[128];
    public readonly byte[] ResolvedSelectedMarks = new byte[TurnSetupChoiceResolvedCapacity];
    // Exact 256 KiB total rent size (blockPayloadBytes + MaxPackedStateBytes == 262,144) so ArrayPool never rounds up 2x!
    public readonly PackedStateArena StagingArena = new(blockPayloadBytes: (256 * 1024) - HotLimits.MaxPackedStateBytes);
    public readonly PackedStateArena ChoiceArena = new(blockPayloadBytes: (256 * 1024) - HotLimits.MaxPackedStateBytes);

    public HotStagedChild[] StagedChildren = [];
    public int StagedChildCount;
    public HotChoiceSelection[] StagedChoices = [];
    public int StagedChoiceCount;

    // ChoiceProbe memoization buffers (lazily allocated on first choice probe; 0 B on non-choice fights).
    public HotChoiceProbeCacheEntry[]? SharedProbeCacheView;
    public ulong PolicyFingerprint;
    public HotChoiceProbeCacheEntry[]? LocalProbeCache;
    public byte LocalProbeGen;
    public byte[]? ChoiceProbePackBuf;
    public HotChoiceProbeCacheEntry[] PendingProbeEntries = [];
    public int PendingProbeCount;

    // Certified 1-turn forced-EndTurn lower-bound lookahead buffers (initialized once on coordinator thread
    // before Workers.Run so ExpandWorker allocates 0 B on the hot path).
    public HotForcedEndTurnBoundCache? ForcedBoundCacheView;
    public byte ForcedBoundPolicyId;
    public HotChoiceSelection[]? ForcedEndTurnOptBuf;
    public HotChoicePrefix[]? ForcedEndTurnLayerA;
    public HotChoicePrefix[]? ForcedEndTurnLayerB;
    public byte[]? ForcedEndTurnPackBuf;
    public HotPendingForcedBoundEntry[]? PendingForcedBounds;
    public PackedStateArena? PendingForcedBoundArena;
    public int[]? LocalForcedBoundIndices;
    public byte[]? LocalForcedBoundSlotGen;
    public byte LocalForcedBoundGen;
    public int PendingForcedBoundCount;

    // Per-wave worker telemetry (aggregated deterministically during commit)
    public int WaveTransitions;
    public int WaveDuplicateCardsPruned;
    public int WaveChoiceBranches;
    public int WaveIncumbentPrunes;
    public int WaveForcedEndTurnPrunes;
    public int WaveForcedEndTurnCacheHits;
    public int WaveForcedEndTurnCacheMisses;
    public int WaveEndTurnPrefixCaptures;
    public int WaveEndTurnPrefixReuses;
    public int WaveCapacityExceededDrops;
    public int WaveEmittedByteDrops;
    public int WaveBranchTruncations;
    public int WaveActionLimitTruncations;
    public int WaveUnverifiedChoicePrunes;
    public int WaveNoOpPotionsPruned;
    public bool HitHandChoiceLimit;
    public bool HitPileChoiceLimit;
    public HotTrackUpperBound WaveDroppedZeroPaidBound;
    public HotTrackUpperBound WaveDroppedPaidBound;
    public bool WaveDroppedAnyUnprovenWin;
    public long WaveAllocatedBytes;
    public long WaveChoiceTreeTicks;
    public long WaveChoiceProbeTicks;
    public long WavePackHashTicks;
    public long WaveEvalTicks;
    public long WaveNonChoiceStepTicks;
    public bool MeasurePhasePerformance;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PoisonWaveDroppedBounds()
    {
        WaveDroppedZeroPaidBound = HotTrackUpperBound.Unbounded;
        WaveDroppedPaidBound = HotTrackUpperBound.Unbounded;
        WaveDroppedAnyUnprovenWin = true;
    }

    public void ResetWave()
    {
        if (StagedChildCount > 0)
        {
            for (int i = 0; i < StagedChildCount; i++)
                StagedChildren[i].Cold = null;
        }
        if (LocalChoiceTtHasCold)
        {
            Array.Clear(LocalChoiceTtColds);
            LocalChoiceTtHasCold = false;
        }
        if (PendingForcedBoundCount > 0 && PendingForcedBounds != null)
        {
            for (int i = 0; i < PendingForcedBoundCount; i++)
                PendingForcedBounds[i].Cold = null;
        }
        StagedChildCount = 0;
        StagedChoiceCount = 0;
        PendingProbeCount = 0;
        PendingForcedBoundCount = 0;
        ForcedBoundCacheView = null;
        WaveTransitions = 0;
        WaveDuplicateCardsPruned = 0;
        WaveChoiceBranches = 0;
        WaveIncumbentPrunes = 0;
        WaveForcedEndTurnPrunes = 0;
        WaveForcedEndTurnCacheHits = 0;
        WaveForcedEndTurnCacheMisses = 0;
        WaveEndTurnPrefixCaptures = 0;
        WaveEndTurnPrefixReuses = 0;
        WaveCapacityExceededDrops = 0;
        WaveEmittedByteDrops = 0;
        WaveBranchTruncations = 0;
        WaveActionLimitTruncations = 0;
        WaveUnverifiedChoicePrunes = 0;
        WaveNoOpPotionsPruned = 0;
        HitHandChoiceLimit = false;
        HitPileChoiceLimit = false;
        WaveDroppedZeroPaidBound = HotTrackUpperBound.Dead;
        WaveDroppedPaidBound = HotTrackUpperBound.Dead;
        WaveDroppedAnyUnprovenWin = false;
        WaveAllocatedBytes = 0;
        WaveChoiceTreeTicks = 0;
        WaveChoiceProbeTicks = 0;
        WavePackHashTicks = 0;
        WaveEvalTicks = 0;
        WaveNonChoiceStepTicks = 0;
        StagingArena.Reset(retainBlocks: true);
    }

    public void PrepareParents(int parentCount)
    {
        int children = parentCount * MaxStagedChildrenPerParent;
        int choices = children * HotLimits.MaxChoicesPerAction;
        if (StagedChildren.Length < children)
        {
            if (StagedChildren.Length > 0)
                ArrayPool<HotStagedChild>.Shared.Return(StagedChildren, clearArray: true);
            StagedChildren = ArrayPool<HotStagedChild>.Shared.Rent(children);
        }
        if (StagedChoices.Length < choices)
        {
            if (StagedChoices.Length > 0)
                ArrayPool<HotChoiceSelection>.Shared.Return(StagedChoices);
            StagedChoices = ArrayPool<HotChoiceSelection>.Shared.Rent(choices);
        }
        StagingArena.PrepareAdditionalBytes((long)parentCount * MaxStagedBytesPerParent);
        ChoiceArena.Reset(retainBlocks: true);
        ChoiceArena.PrepareAdditionalBytes((long)ChoiceResolvedCapacity * 4096);
    }

    public void BeginParent()
    {
        if (StagedChildren.Length - StagedChildCount < MaxStagedChildrenPerParent)
        {
            int nextLen = Math.Max(StagedChildren.Length * 2, StagedChildCount + MaxStagedChildrenPerParent);
            HotStagedChild[] grown = ArrayPool<HotStagedChild>.Shared.Rent(nextLen);
            if (StagedChildCount > 0)
                StagedChildren.AsSpan(0, StagedChildCount).CopyTo(grown);
            if (StagedChildren.Length > 0)
                ArrayPool<HotStagedChild>.Shared.Return(StagedChildren, clearArray: true);
            StagedChildren = grown;
        }
        int neededChoices = MaxStagedChildrenPerParent * HotLimits.MaxChoicesPerAction;
        if (StagedChoices.Length - StagedChoiceCount < neededChoices)
        {
            int nextLen = Math.Max(StagedChoices.Length * 2, StagedChoiceCount + neededChoices);
            HotChoiceSelection[] grown = ArrayPool<HotChoiceSelection>.Shared.Rent(nextLen);
            if (StagedChoiceCount > 0)
                StagedChoices.AsSpan(0, StagedChoiceCount).CopyTo(grown);
            if (StagedChoices.Length > 0)
                ArrayPool<HotChoiceSelection>.Shared.Return(StagedChoices);
            StagedChoices = grown;
        }
        _parentChildStart = StagedChildCount;
        _parentByteStart = StagingArena.TotalCommittedBytes;
        if (LocalProbeCache != null)
        {
            if (++LocalProbeGen == 0)
            {
                Array.Clear(LocalProbeCache);
                LocalProbeGen = 1;
            }
        }
    }

    public void AddPendingProbeEntry(in HotChoiceProbeCacheEntry entry)
    {
        if (PendingProbeCount >= PendingProbeEntries.Length)
        {
            int nextLen = PendingProbeEntries.Length == 0 ? 256 : PendingProbeEntries.Length * 2;
            Array.Resize(ref PendingProbeEntries, nextLen);
        }
        PendingProbeEntries[PendingProbeCount++] = entry;
    }

    public bool CanStagePackedState(int bytes)
    {
        if (StagingArena.TotalCommittedBytes - _parentByteStart + ((bytes + 7) & ~7) <= MaxStagedBytesPerParent)
            return true;
        WaveEmittedByteDrops++;
        WaveCapacityExceededDrops++;
        PoisonWaveDroppedBounds();
        return false;
    }

    public bool CanStageChild()
    {
        if (StagedChildCount - _parentChildStart < MaxStagedChildrenPerParent)
            return true;
        WaveCapacityExceededDrops++;
        PoisonWaveDroppedBounds();
        return false;
    }

    public int AppendStagedChoices(ReadOnlySpan<HotChoiceSelection> choices)
    {
        int len = choices.Length;
        if (len == 0)
            return -1;
        int start = StagedChoiceCount;
        choices.CopyTo(StagedChoices.AsSpan(start, len));
        StagedChoiceCount += len;
        return start;
    }

    public void AddStagedChild(in HotStagedChild child)
    {
        StagedChildren[StagedChildCount++] = child;
    }

    public void EnsureForcedEndTurnBuffers()
    {
        ForcedEndTurnOptBuf ??= new HotChoiceSelection[128];
        ForcedEndTurnLayerA ??= new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
        ForcedEndTurnLayerB ??= new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
        ForcedEndTurnPackBuf ??= new byte[HotLimits.MaxPackedStateBytes];
        PendingForcedBounds ??= new HotPendingForcedBoundEntry[MaxPendingForcedBoundsPerWave];
        PendingForcedBoundArena ??= new PackedStateArena(blockPayloadBytes: MaxPendingForcedBoundBytesPerWave);
        LocalForcedBoundIndices ??= new int[LocalForcedBoundTableSize];
        LocalForcedBoundSlotGen ??= new byte[LocalForcedBoundTableSize];
    }

    public void PrepareForcedEndTurnWave(HotForcedEndTurnBoundCache cache, byte policyId)
    {
        EnsureForcedEndTurnBuffers();
        ForcedBoundCacheView = cache;
        ForcedBoundPolicyId = policyId;
        PendingForcedBoundCount = 0;
        PendingForcedBoundArena!.Reset(retainBlocks: true);
        if (++LocalForcedBoundGen == 0)
        {
            Array.Clear(LocalForcedBoundSlotGen!);
            LocalForcedBoundGen = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryLookupLocalPendingForcedBound(
        in HotHash128 stateHash,
        ReadOnlySpan<byte> packedSpan,
        HotColdSidecar? cold,
        in HotForcedEndTurnConstraintKey key,
        out HotTrackUpperBound bound)
    {
        if (PendingForcedBoundCount == 0 || LocalForcedBoundIndices == null || LocalForcedBoundSlotGen == null || PendingForcedBounds == null || PendingForcedBoundArena == null)
        {
            bound = default;
            return false;
        }

        byte gen = LocalForcedBoundGen;
        int start = (int)(key.ComputeBucketHash(in stateHash) & LocalForcedBoundTableMask);
        for (int probe = 0; probe < 4; probe++)
        {
            int slot = (start + probe) & LocalForcedBoundTableMask;
            if (LocalForcedBoundSlotGen[slot] != gen)
                break;

            int entryIdx = LocalForcedBoundIndices[slot];
            ref readonly HotPendingForcedBoundEntry e = ref PendingForcedBounds[entryIdx];
            if (e.Hash == stateHash
                && e.Key.Equals(key)
                && e.StagedHandle.Length == packedSpan.Length
                && HotHash.PackedEquals(PendingForcedBoundArena.GetSpan(e.StagedHandle), e.Cold, packedSpan, cold))
            {
                bound = e.Bound;
                return true;
            }
        }

        bound = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void TryRecordPendingForcedBound(
        in HotHash128 stateHash,
        ReadOnlySpan<byte> packedSpan,
        HotColdSidecar? cold,
        in HotForcedEndTurnConstraintKey key,
        in HotTrackUpperBound bound)
    {
        if (PendingForcedBoundCount >= MaxPendingForcedBoundsPerWave
            || PendingForcedBounds == null
            || PendingForcedBoundArena == null
            || LocalForcedBoundIndices == null
            || LocalForcedBoundSlotGen == null)
        {
            return;
        }

        int aligned = (packedSpan.Length + 7) & ~7;
        if (PendingForcedBoundArena.TotalCommittedBytes + aligned > MaxPendingForcedBoundBytesPerWave)
            return;

        Span<byte> dst = PendingForcedBoundArena.Reserve(packedSpan.Length);
        packedSpan.CopyTo(dst);
        HotStateHandle handle = PendingForcedBoundArena.CommitReserved(packedSpan.Length);

        int entryIdx = PendingForcedBoundCount++;
        PendingForcedBounds[entryIdx] = new HotPendingForcedBoundEntry
        {
            Hash = stateHash,
            StagedHandle = handle,
            Cold = cold,
            Key = key,
            Bound = bound,
        };

        byte gen = LocalForcedBoundGen;
        int start = (int)(key.ComputeBucketHash(in stateHash) & LocalForcedBoundTableMask);
        for (int probe = 0; probe < 4; probe++)
        {
            int slot = (start + probe) & LocalForcedBoundTableMask;
            if (LocalForcedBoundSlotGen[slot] != gen)
            {
                LocalForcedBoundSlotGen[slot] = gen;
                LocalForcedBoundIndices[slot] = entryIdx;
                return;
            }
        }
    }

    public void Dispose()
    {
        StagingArena.Dispose();
        ChoiceArena.Dispose();
        PendingForcedBoundArena?.Dispose();
        if (PendingForcedBounds != null)
            Array.Clear(PendingForcedBounds);
        if (StagedChildren.Length > 0)
            ArrayPool<HotStagedChild>.Shared.Return(StagedChildren, clearArray: true);
        if (StagedChoices.Length > 0)
            ArrayPool<HotChoiceSelection>.Shared.Return(StagedChoices);
    }
}

internal readonly struct HotWaveExpansionConfig
{
    public readonly bool AllowPaidOptionalPotions;
    public readonly bool AllowPaidOptionalPotionsInContinuation;
    public readonly bool AllowZeroCostOptionalPotions;
    public readonly bool AllowZeroCostOptionalPotionsInContinuation;
    public readonly bool AllowForcedPotions;
    public readonly bool AllowForcedPotionsInContinuation;
    public readonly int MaxPotionUses;
    public readonly int MaxOptionalPaidPotions;
    public readonly int MaxOptionalPotionStrategicCost;
    public readonly int MinPaidPotionTurn;
    public readonly int MaxCardBranchesPerNode;
    public readonly int MaxHandChoiceBranches;
    public readonly int MaxPileChoiceBranches;
    public readonly HotEvalMode EvalMode;
    public readonly bool AllowEndTurn;
    public readonly bool EnableTurnBoundaryRollouts;
    public readonly bool EndTurnOnly;
    public readonly bool EnableChoiceLookahead;
    public readonly bool EnableStructuralDedup;
    public readonly bool ComputeStructSigs;
    public readonly bool RelaxRunEndingOngoingHp;
    public readonly byte ChoiceScreeningTier;
    public readonly bool DisableDuplicateHandPruning;
    public readonly bool DisableCertifiedIncumbentPruning;
    public readonly bool DisableNoOpPotionPruning;

    public bool AllowAnyPotions => AllowPaidOptionalPotions || AllowZeroCostOptionalPotions || AllowForcedPotions;

    public HotWaveExpansionConfig(
        bool allowPaidOptionalPotions,
        bool allowZeroCostOptionalPotions,
        bool allowForcedPotions,
        int maxPotionUses,
        int maxCardBranchesPerNode,
        int maxHandChoiceBranches,
        int maxPileChoiceBranches,
        HotEvalMode evalMode = HotEvalMode.Balanced,
        bool allowEndTurn = true,
        bool enableTurnBoundaryRollouts = true,
        bool endTurnOnly = false,
        bool enableChoiceLookahead = true,
        bool enableStructuralDedup = false,
        bool computeStructSigs = false,
        bool relaxRunEndingOngoingHp = false,
        byte choiceScreeningTier = 0,
        int maxOptionalPaidPotions = -1,
        int maxOptionalPotionStrategicCost = -1,
        int minPaidPotionTurn = 0,
        bool? allowPaidOptionalPotionsInContinuation = null,
        bool disableDuplicateHandPruning = false,
        bool disableCertifiedIncumbentPruning = false,
        bool disableNoOpPotionPruning = false,
        bool? allowZeroCostOptionalPotionsInContinuation = null,
        bool? allowForcedPotionsInContinuation = null)
    {
        AllowPaidOptionalPotions = allowPaidOptionalPotions;
        AllowPaidOptionalPotionsInContinuation = allowPaidOptionalPotionsInContinuation ?? allowPaidOptionalPotions;
        AllowZeroCostOptionalPotions = allowZeroCostOptionalPotions;
        AllowZeroCostOptionalPotionsInContinuation = allowZeroCostOptionalPotionsInContinuation ?? allowZeroCostOptionalPotions;
        AllowForcedPotions = allowForcedPotions;
        AllowForcedPotionsInContinuation = allowForcedPotionsInContinuation ?? allowForcedPotions;
        MaxPotionUses = maxPotionUses;
        MaxOptionalPaidPotions = maxOptionalPaidPotions;
        MaxOptionalPotionStrategicCost = maxOptionalPotionStrategicCost;
        MinPaidPotionTurn = minPaidPotionTurn;
        MaxCardBranchesPerNode = maxCardBranchesPerNode;
        MaxHandChoiceBranches = maxHandChoiceBranches;
        MaxPileChoiceBranches = maxPileChoiceBranches;
        EvalMode = evalMode;
        AllowEndTurn = allowEndTurn;
        EnableTurnBoundaryRollouts = enableTurnBoundaryRollouts;
        EndTurnOnly = endTurnOnly;
        EnableChoiceLookahead = enableChoiceLookahead;
        EnableStructuralDedup = enableStructuralDedup;
        ComputeStructSigs = computeStructSigs;
        RelaxRunEndingOngoingHp = relaxRunEndingOngoingHp;
        ChoiceScreeningTier = choiceScreeningTier;
        DisableDuplicateHandPruning = disableDuplicateHandPruning;
        DisableCertifiedIncumbentPruning = disableCertifiedIncumbentPruning;
        DisableNoOpPotionPruning = disableNoOpPotionPruning;
    }
}

internal struct HotWaveStats
{
    public int ExpandedParents;
    /// <summary>Coordinator-thread post-<c>CommitWave</c> committed parent count (strictly DOP-invariant).</summary>
    public int CommittedParents;
    /// <summary>Coordinator-thread post-<c>CommitWave</c> admitted child count (strictly DOP-invariant).</summary>
    public int CommittedChildren;
    public int Transitions;
    public int DuplicateCardsPruned;
    public int ChoiceBranches;
    public int IncumbentPrunes;
    public int ForcedEndTurnPrunes;
    // Per-worker PendingForcedBoundArena memoization counters: misses only trigger pure
    // HotForcedEndTurnBoundEngine.ComputeUncached recomputation (timing-only, never pruning/node counts).
    public int ForcedEndTurnCacheHits;
    public int ForcedEndTurnCacheMisses;
    public int ForcedEndTurnL2Tightens;
    public int TranspositionPrunes;
    public int FingerprintOnlyTranspositionPrunes;
    public int EndTurnPrefixCaptures;
    public int EndTurnPrefixReuses;
    public int StandPatProbes;
    public int CapacityExceededDrops;
    public bool PackedStateLimitReached;
    public bool NodeArenaLimitReached;
    public readonly bool HardCapacityLimitReached => PackedStateLimitReached || NodeArenaLimitReached;
    public int MidTurnCompactions;
    public int BetweenBatchCompactions;
    public int PeakNextTurnCandidates;
    public long PeakBatchStagedBytes;
    /// <summary>Peak committed payload bytes in main <see cref="PackedStateArena"/> after <c>CommitWave</c> (DOP-invariant).</summary>
    public long PeakPackedStateBytes;
    /// <summary>Peak simultaneous <c>main + live</c> packed payload bytes held during compaction (DOP-invariant).</summary>
    public long PeakCompactionCombinedPackedBytes;
    public long CompactionLiveBytesCopied;
    public long CompactionBytesReclaimed;
    public bool HitBeamLimit;
    public int EmittedByteDrops;
    public int BranchTruncations;
    public int ActionLimitTruncations;
    public int UnverifiedChoicePrunes;
    public int NoOpPotionsPruned;
    public bool HitParentLimit;
    public bool HitTurnNodeLimit;
    public bool HitHandChoiceLimit;
    public bool HitPileChoiceLimit;
    public int ParallelWaves;
    public int ParallelWorkItems;
    public int MaxConcurrency;
    public long WorkerAllocatedBytes;
    public long StageWallTicks;
    public long CommitWallTicks;
    public long PruneMidWallTicks;
    public long PruneTurnWallTicks;
    public long CompactWallTicks;
    public long StandPatWallTicks;
    public long ChoiceTreeCpuTicks;
    public long ChoiceProbeCpuTicks;
    public long PackHashCpuTicks;
    public long EvalCpuTicks;
    public long NonChoiceStepCpuTicks;
}

/// <summary>
/// Lock-free coarse-wave parallel expander using private worker <see cref="HotExpansionWorkspace"/>s
/// and strict parent-index ordered commit on the coordinator thread.
/// Guarantees 100% deterministic byte-for-byte parity between <c>DOP=1</c> and <c>DOP=8/16</c>,
/// graceful <see cref="HotCapacityExceededException"/> branch containment, sound potion dedup/no-op
/// hygiene, and <see cref="HotActionKind.TurnSetup"/> root expansion.
/// </summary>
internal sealed class HotParallelExpander : IDisposable
{
    internal const long PackedStateByteLimit = 256L * 1024 * 1024;

    private static HotTtQuality BuildTtQuality(
        in HotFastSummary summary, in HotSearchPolicy policy, long score, int potionCost, ushort actionCount,
        ushort potionMask, byte potionCount, byte optionalPaidCount, byte explicitCount, byte actionsThisTurn,
        int maxPotionUses, int maxOptionalPaidPotions = -1)
    {
        int potionCeiling = maxPotionUses < 0 ? byte.MaxValue : maxPotionUses;
        if (policy.EffectivePotionPolicy == SolverPotionPolicy.Disabled)
            potionCeiling = Math.Min(potionCeiling, policy.ForcedDirectiveCount);
        byte remExplicit = potionCeiling == byte.MaxValue ? byte.MaxValue : (byte)Math.Max(0, potionCeiling - explicitCount);
        if (maxOptionalPaidPotions >= 0)
        {
            byte remPaid = (byte)Math.Max(0, maxOptionalPaidPotions - optionalPaidCount);
            if (remPaid < remExplicit)
                remExplicit = remPaid;
        }

        return new HotTtQuality(
            score, summary.HpLost, potionCost, summary.PotionInventoryCreditHp,
            (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
            actionCount, (ushort)(potionMask & policy.ForcedPotionSlotMask), summary.AlchemizeCount,
            potionCount, summary.DeathSaveUseCount, optionalPaidCount,
            (byte)Math.Min(explicitCount, Math.Max(3, policy.MinimumRequiredPotionUses)),
            remExplicit,
            (byte)Math.Max(0, HotBeamRetention.MaxActionsPerTurn - actionsThisTurn));
    }

    private static bool TryAdmitPackedState(PackedStateArena arena, int length, ref HotWaveStats stats)
    {
        if (arena.TotalCommittedBytes + ((length + 7) & ~7) <= PackedStateByteLimit)
            return true;

        stats.PackedStateLimitReached = true;
        stats.CapacityExceededDrops++;
        return false;
    }

    private readonly int _maxWorkers;
    private readonly HotExpansionWorkspace[] _workspaces;
    internal HotSearchWorkers Workers { get; }
    private readonly Action<int> _expandWorker;
    private readonly Action<int> _standPatWorker;
    private HotNodeArena _jobNodes = null!;
    private PackedStateArena _jobStates = null!;
    private HotRules _jobRules = null!;
    private HotSearchPolicy _jobPolicy;
    private HotEvalLookup _jobLookup;
    private short[] _jobPotionCosts = [];
    private HotWaveExpansionConfig _jobConfig;
    private HotIncumbentBound _jobIncumbent;
    private HotEvalMode _jobEvalMode;
    private bool _jobEnableStructuralDedup;
    private bool _jobComputeStructSigs;
    private bool _jobRelaxRunEndingOngoingHp;
    private CancellationToken _jobCancellation;
    private int _jobCount;
    private int _jobWorkers;
    private int _nextJobIndex;
    public bool OmitMonsterLogOverflow { get; set; }
    public bool MeasurePhasePerformance { get; set; }
    private int[] _jobParents;
    private int[] _parentOwner;
    private int[] _parentSliceStart;
    private int[] _parentSliceCount;
    private int[] _parentProbeStart;
    private int[] _parentProbeCount;
    private int[] _parentForcedBoundStart;
    private int[] _parentForcedBoundCount;
    private int _parentMapCapacity;
    private const int SharedProbeCacheSets = 65_536;
    private const int SharedProbeCacheSetMask = SharedProbeCacheSets - 1;
    private const int SharedProbeCacheEntries = SharedProbeCacheSets * 2;
    private HotChoiceProbeCacheEntry[]? _sharedProbeCache;
    private HotRules? _sharedProbeCacheRules;
    private HotForcedEndTurnBoundCache? _forcedEndTurnCache;
    private HotStagedChild[] _standPatResults = new HotStagedChild[32];
    private bool[] _standPatExecuted = new bool[32];
    private int[] _standPatOwnerWs = new int[32];
    private int[] _standPatMissNodeIds = new int[32];
    private int[] _standPatCandToMiss = new int[32];
    private readonly Dictionary<HotHash128, HotStandPatResult> _standPatCache = [];
    private bool _disposed;

    public HotParallelExpander(int maxDegreeOfParallelism)
    {
        _maxWorkers = Math.Clamp(maxDegreeOfParallelism, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);
        // Expansion and stand-pat share one workspace per worker.
        _workspaces = new HotExpansionWorkspace[_maxWorkers];
        for (int i = 0; i < _maxWorkers; i++)
            _workspaces[i] = new HotExpansionWorkspace();

        Workers = new HotSearchWorkers(_maxWorkers);
        _expandWorker = ExpandWorker;
        _standPatWorker = StandPatWorker;
        _parentMapCapacity = 512;
        _jobParents = new int[_parentMapCapacity];
        _parentOwner = new int[_parentMapCapacity];
        _parentSliceStart = new int[_parentMapCapacity];
        _parentSliceCount = new int[_parentMapCapacity];
        _parentProbeStart = new int[_parentMapCapacity];
        _parentProbeCount = new int[_parentMapCapacity];
        _parentForcedBoundStart = new int[_parentMapCapacity];
        _parentForcedBoundCount = new int[_parentMapCapacity];
    }

    public int StandPatCacheCount => _standPatCache.Count;

    public HotTrackUpperBound LastWaveDroppedZeroPaidBound { get; private set; } = HotTrackUpperBound.Dead;
    public HotTrackUpperBound LastWaveDroppedPaidBound { get; private set; } = HotTrackUpperBound.Dead;
    public bool LastWaveDroppedAnyUnprovenWin { get; private set; }

    public void ClearStandPatCache() => _standPatCache.Clear();

    /// <summary>
    /// Staged children remain in their worker arenas until the next expansion or stand-pat batch.
    /// </summary>
    public (int Nodes, int Choices, long Bytes) StageWave(
        ReadOnlySpan<int> parentIds,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        ref HotWaveStats stats,
        CancellationToken cancellationToken)
    {
        LastWaveDroppedZeroPaidBound = HotTrackUpperBound.Dead;
        LastWaveDroppedPaidBound = HotTrackUpperBound.Dead;
        LastWaveDroppedAnyUnprovenWin = false;

        int parentCount = parentIds.Length;
        if (parentCount == 0)
        {
            _jobCount = 0;
            return default;
        }

        EnsureParentMapCapacity(parentCount);

        int workerCount = _maxWorkers == 1 || parentCount <= 2
            ? 1
            : Math.Min(_maxWorkers, parentCount);

        for (int w = 0; w < workerCount; w++)
            _workspaces[w].ResetWave();
        PrepareBatch(parentCount, workerCount);

        parentIds.CopyTo(_jobParents);
        SetJob(nodeArena, mainStateArena, rules, in policy, in evalLookup, parentCount, workerCount, cancellationToken,
            relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
        _jobPotionCosts = rootPotionCosts;
        _jobConfig = config;
        _jobIncumbent = frozenIncumbent;

        bool enableForcedEndTurnLookahead = !config.DisableCertifiedIncumbentPruning
            && !policy.HasForcedDirectives
            && HotEvaluator.HasActiveCertifiedIncumbent(in frozenIncumbent);
        if (enableForcedEndTurnLookahead)
        {
            _forcedEndTurnCache ??= new HotForcedEndTurnBoundCache();
            byte forcedPolicyId = _forcedEndTurnCache.ResolvePolicyId(rules, in policy);
            for (int w = 0; w < workerCount; w++)
                _workspaces[w].PrepareForcedEndTurnWave(_forcedEndTurnCache, forcedPolicyId);
        }

        if (workerCount > 1)
        {
            stats.ParallelWaves++;
            stats.ParallelWorkItems += parentCount;
            stats.MaxConcurrency = Math.Max(stats.MaxConcurrency, workerCount);
        }
        Workers.Run(workerCount, _expandWorker);

        cancellationToken.ThrowIfCancellationRequested();

        // Aggregate worker counters deterministically (sum over 0..workerCount-1)
        stats.ExpandedParents += parentCount;
        if (config.EndTurnOnly)
            stats.StandPatProbes += parentCount;
        int stagedNodes = 0, stagedChoices = 0, pendingProbes = 0, pendingForcedBounds = 0;
        long actualStagedBytes = 0;
        HotTrackUpperBound waveDroppedZero = HotTrackUpperBound.Dead;
        HotTrackUpperBound waveDroppedPaid = HotTrackUpperBound.Dead;
        bool waveDroppedAnyUnprovenWin = false;
        bool wavePoisoned = false;
        for (int w = 0; w < workerCount; w++)
        {
            HotExpansionWorkspace ws = _workspaces[w];
            stagedNodes += ws.StagedChildCount;
            stagedChoices += ws.StagedChoiceCount;
            pendingProbes += ws.PendingProbeCount;
            pendingForcedBounds += ws.PendingForcedBoundCount;
            actualStagedBytes += ws.StagingArena.TotalCommittedBytes;
            stats.Transitions += ws.WaveTransitions;
            stats.DuplicateCardsPruned += ws.WaveDuplicateCardsPruned;
            stats.ChoiceBranches += ws.WaveChoiceBranches;
            stats.IncumbentPrunes += ws.WaveIncumbentPrunes;
            stats.ForcedEndTurnPrunes += ws.WaveForcedEndTurnPrunes;
            stats.ForcedEndTurnCacheHits += ws.WaveForcedEndTurnCacheHits;
            stats.ForcedEndTurnCacheMisses += ws.WaveForcedEndTurnCacheMisses;
            stats.EndTurnPrefixCaptures += ws.WaveEndTurnPrefixCaptures;
            stats.EndTurnPrefixReuses += ws.WaveEndTurnPrefixReuses;
            stats.CapacityExceededDrops += ws.WaveCapacityExceededDrops;
            stats.EmittedByteDrops += ws.WaveEmittedByteDrops;
            stats.BranchTruncations += ws.WaveBranchTruncations;
            stats.ActionLimitTruncations += ws.WaveActionLimitTruncations;
            stats.UnverifiedChoicePrunes += ws.WaveUnverifiedChoicePrunes;
            stats.NoOpPotionsPruned += ws.WaveNoOpPotionsPruned;
            stats.HitHandChoiceLimit |= ws.HitHandChoiceLimit;
            stats.HitPileChoiceLimit |= ws.HitPileChoiceLimit;
            stats.WorkerAllocatedBytes += ws.WaveAllocatedBytes;
            stats.ChoiceTreeCpuTicks += ws.WaveChoiceTreeTicks;
            stats.ChoiceProbeCpuTicks += ws.WaveChoiceProbeTicks;
            stats.PackHashCpuTicks += ws.WavePackHashTicks;
            stats.EvalCpuTicks += ws.WaveEvalTicks;
            stats.NonChoiceStepCpuTicks += ws.WaveNonChoiceStepTicks;
            if (ws.WaveDuplicateCardsPruned > 0
                || ws.WaveNoOpPotionsPruned > 0
                || ws.WaveCapacityExceededDrops > 0
                || ws.WaveUnverifiedChoicePrunes > 0)
            {
                wavePoisoned = true;
            }
            waveDroppedZero = HotTrackUpperBound.UnionOf(in waveDroppedZero, in ws.WaveDroppedZeroPaidBound);
            waveDroppedPaid = HotTrackUpperBound.UnionOf(in waveDroppedPaid, in ws.WaveDroppedPaidBound);
            waveDroppedAnyUnprovenWin |= ws.WaveDroppedAnyUnprovenWin;
        }
        if (wavePoisoned)
        {
            LastWaveDroppedZeroPaidBound = HotTrackUpperBound.Unbounded;
            LastWaveDroppedPaidBound = HotTrackUpperBound.Unbounded;
            LastWaveDroppedAnyUnprovenWin = true;
        }
        else
        {
            LastWaveDroppedZeroPaidBound = waveDroppedZero;
            LastWaveDroppedPaidBound = waveDroppedPaid;
            LastWaveDroppedAnyUnprovenWin = waveDroppedAnyUnprovenWin;
        }

        if (pendingProbes > 0)
        {
            if (_sharedProbeCache == null)
            {
                _sharedProbeCache = new HotChoiceProbeCacheEntry[SharedProbeCacheEntries];
                _sharedProbeCacheRules = rules;
            }
            else if (!ReferenceEquals(_sharedProbeCacheRules, rules))
            {
                Array.Clear(_sharedProbeCache);
                _sharedProbeCacheRules = rules;
            }
            HotChoiceProbeCacheEntry[] sharedCache = _sharedProbeCache;
            // Strict deterministic parent-index commit order (2-way MRU; DOP=1 == DOP=8 exact).
            for (int p = 0; p < parentCount; p++)
            {
                int pCount = _parentProbeCount[p];
                if (pCount <= 0)
                    continue;
                HotExpansionWorkspace ws = _workspaces[_parentOwner[p]];
                int pStart = _parentProbeStart[p];
                for (int k = 0; k < pCount; k++)
                {
                    ref readonly HotChoiceProbeCacheEntry e = ref ws.PendingProbeEntries[pStart + k];
                    int baseIdx = ComputeChoiceProbeCacheSlot(e.KeyLo, e.KeyHi, e.Meta, SharedProbeCacheSetMask) << 1;
                    ref HotChoiceProbeCacheEntry w0 = ref sharedCache[baseIdx];
                    if (w0.Meta == e.Meta && w0.KeyLo == e.KeyLo && w0.KeyHi == e.KeyHi)
                    {
                        w0 = e;
                    }
                    else
                    {
                        sharedCache[baseIdx + 1] = w0;
                        w0 = e;
                    }
                }
            }
        }

        if (pendingForcedBounds > 0 && _forcedEndTurnCache != null)
        {
            // Strict deterministic parent-index commit order (exact PackedEquals + ConstraintKey; DOP=1 == DOP=8 exact).
            for (int p = 0; p < parentCount; p++)
            {
                int fbCount = _parentForcedBoundCount[p];
                if (fbCount <= 0)
                    continue;
                HotExpansionWorkspace ws = _workspaces[_parentOwner[p]];
                if (ws.PendingForcedBounds == null || ws.PendingForcedBoundArena == null)
                    continue;
                int fbStart = _parentForcedBoundStart[p];
                for (int k = 0; k < fbCount; k++)
                {
                    ref HotPendingForcedBoundEntry e = ref ws.PendingForcedBounds[fbStart + k];
                    ReadOnlySpan<byte> stagedPacked = ws.PendingForcedBoundArena.GetSpan(e.StagedHandle);
                    _forcedEndTurnCache.TryInsert(in e.Hash, stagedPacked, e.Cold, in e.Key, in e.Bound);
                    e.Cold = null;
                }
            }
            for (int w = 0; w < workerCount; w++)
                _workspaces[w].PendingForcedBoundCount = 0;
        }

        stats.PeakBatchStagedBytes = Math.Max(stats.PeakBatchStagedBytes, actualStagedBytes);
        return (stagedNodes, stagedChoices, actualStagedBytes);
    }

    /// <summary>
    /// Tightens an L2 lossless-prefix turn-boundary node's certified upper bound via cached 1-turn
    /// forced-<c>EndTurn</c> lookahead when the node is at a provable forced turn boundary under the
    /// target track permissions (e.g., bricked next-turn hand with zero playable cards and zero allowed potions).
    /// Runs on the coordinator thread reusing workspace 0 and the shared exact <see cref="HotForcedEndTurnBoundCache"/>.
    /// </summary>
    internal HotTrackUpperBound RefineL2FrontierNodeBound(
        in HotSearchNode node,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotTrackUpperBound staticBound,
        bool allowPaidInContinuation,
        bool allowFreeInContinuation,
        bool allowForcedInContinuation,
        bool paidTrackRequiresSpend,
        int maxPotionUses,
        int nodeNetPotionCostCenti,
        ref HotWaveStats stats,
        int maxOptionalPaidPotions = -1)
    {
        if (staticBound.IsDead || node.StateHandle.Length <= 0)
            return staticBound;

        HotExpansionWorkspace ws = _workspaces[0];
        ReadOnlySpan<byte> packedSpan = mainStateArena.GetSpan(node.StateHandle);
        HotStatePacker.Unpack(packedSpan, ref ws.ParentState);

        HotForcedEndTurnBoundEngine.ResolveContinuationPaidPermissions(
            in ws.ParentState,
            node.PotionMask,
            node.OptionalPaidPotionCount,
            in policy,
            allowPaidInContinuation,
            maxOptionalPaidPotions,
            out bool allowPaidCont,
            out bool allowPaidGeneratedCont);

        bool canUseMoreExplicit = maxPotionUses < 0 || node.ExplicitPotionCount < maxPotionUses;
        if (!HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                in ws.ParentState,
                node.Cold,
                rules,
                in policy,
                allowPaidCont,
                allowFreeInContinuation,
                allowForcedInContinuation,
                canUseMoreExplicit,
                allowPaidGeneratedCont))
        {
            return staticBound;
        }

        _forcedEndTurnCache ??= new HotForcedEndTurnBoundCache();
        ws.EnsureForcedEndTurnBuffers();
        ws.ForcedEndTurnScratch.OmitMonsterLogOverflow = OmitMonsterLogOverflow && rules.CanOmitMonsterLogOverflow;
        byte policyId = _forcedEndTurnCache.ResolvePolicyId(rules, in policy);

        HotForcedEndTurnTrackFlags flags = HotForcedEndTurnTrackFlags.None;
        if (allowPaidCont) flags |= HotForcedEndTurnTrackFlags.AllowPaidInContinuation;
        if (allowPaidGeneratedCont) flags |= HotForcedEndTurnTrackFlags.AllowPaidGeneratedInContinuation;
        if (allowFreeInContinuation) flags |= HotForcedEndTurnTrackFlags.AllowFreeInContinuation;
        if (allowForcedInContinuation) flags |= HotForcedEndTurnTrackFlags.AllowForcedInContinuation;
        if (paidTrackRequiresSpend) flags |= HotForcedEndTurnTrackFlags.PaidTrackRequiresSpend;
        if (canUseMoreExplicit) flags |= HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions;

        HotForcedEndTurnConstraintKey key = new(
            policyId: policyId,
            currentPotionMask: node.PotionMask,
            currentOptionalPaidCount: node.OptionalPaidPotionCount,
            currentExplicitPotionCount: node.ExplicitPotionCount,
            currentPotionCount: node.PotionCount,
            currentNetPotionCostCenti: nodeNetPotionCostCenti,
            trackFlags: flags);

        HotTrackUpperBound forcedBound;
        if (_forcedEndTurnCache.TryGet(in node.Hash, packedSpan, node.Cold, in key, out forcedBound))
        {
            stats.ForcedEndTurnCacheHits++;
        }
        else
        {
            stats.ForcedEndTurnCacheMisses++;
            forcedBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                in ws.ParentState,
                node.Cold,
                rules,
                in policy,
                in key,
                ref ws.ForcedEndTurnBaseState,
                ref ws.ForcedEndTurnWorkState,
                ws.ForcedEndTurnScratch,
                ws.ForcedEndTurnOptBuf!,
                ws.ForcedEndTurnLayerA!,
                ws.ForcedEndTurnLayerB!);
            _forcedEndTurnCache.TryInsert(in node.Hash, packedSpan, node.Cold, in key, in forcedBound);
        }

        HotTrackUpperBound refined = staticBound.TighterOf(in forcedBound);
        if (HotTrackUpperBound.CompareLex(in refined, in staticBound) < 0)
            stats.ForcedEndTurnL2Tightens++;
        return refined;
    }

    public void CommitWave(
        (int Nodes, int Choices, long Bytes) batch, PackedStateArena mainStateArena,
        HotTranspositionTable tt, bool disableTranspositionPruning, List<int> nextStepOut,
        List<int> nextTurnOut, List<int> victoriesOut, ref int bestFallbackNodeId,
        ref HotRouteKey bestFallbackKey, ref bool hasBestFallback, ref HotWaveStats stats)
    {
        int jobCount = _jobCount;
        _jobCount = 0;
        if (jobCount <= 0)
            return;
        if (batch.Nodes == 0)
        {
            stats.CommittedParents += jobCount;
            if (mainStateArena.TotalCommittedBytes > stats.PeakPackedStateBytes)
                stats.PeakPackedStateBytes = mainStateArena.TotalCommittedBytes;
            return;
        }
        HotNodeArena nodeArena = _jobNodes;
        ref readonly HotSearchPolicy policy = ref _jobPolicy;
        ref readonly HotWaveExpansionConfig config = ref _jobConfig;
        if (!nodeArena.TryPrepareBatch(batch.Nodes, batch.Choices))
        {
            stats.NodeArenaLimitReached = true;
            return;
        }
        mainStateArena.PrepareAdditionalBytes(Math.Min(batch.Bytes, PackedStateByteLimit - mainStateArena.TotalCommittedBytes));
        if (!disableTranspositionPruning)
            tt.PrepareBatch(batch.Nodes);
        nextStepOut.EnsureCapacity(nextStepOut.Count + batch.Nodes);
        nextTurnOut.EnsureCapacity(nextTurnOut.Count + batch.Nodes);
        victoriesOut.EnsureCapacity(victoriesOut.Count + batch.Nodes);

        // Strict deterministic ordered commit: iterate p = 0 .. parentCount - 1!
        for (int p = 0; p < jobCount; p++)
        {
            int parentNodeId = _jobParents[p];
            ref readonly HotSearchNode parentNode = ref nodeArena.GetRef(parentNodeId);

            int parentTurn = parentNode.Turn;
            int parentActionsThisTurn = parentNode.ActionsThisTurn;
            ushort parentActionCount = parentNode.ActionCount;
            ushort parentPotionMask = parentNode.PotionMask;
            byte parentPotionCount = parentNode.PotionCount;
            byte parentExplicitPotions = parentNode.ExplicitPotionCount;
            byte parentOptionalPaid = parentNode.OptionalPaidPotionCount;
            byte parentAmbergris = parentNode.AmbergrisCount;
            int parentPotionCost = parentNode.PotionStrategicCost;

            HotExpansionWorkspace ws = _workspaces[_parentOwner[p]];
            int sliceStart = _parentSliceStart[p];
            int sliceEnd = sliceStart + _parentSliceCount[p];

            for (int c = sliceStart; c < sliceEnd; c++)
            {
                ref readonly HotStagedChild staged = ref ws.StagedChildren[c];
                ReadOnlySpan<byte> stagedBytes = ws.StagingArena.GetSpan(staged.StagedHandle);

                ushort nextActionCount = (ushort)Math.Min(ushort.MaxValue, parentActionCount + 1);
                ushort nextPotionMask = (ushort)(parentPotionMask | staged.PotionSlotBit);
                byte nextPotionCount = (byte)Math.Min(byte.MaxValue, parentPotionCount + staged.PotionCountDelta);
                byte nextExplicitPotions = (byte)Math.Min(byte.MaxValue, parentExplicitPotions + staged.ExplicitPotionDelta);
                byte nextOptionalPaid = (byte)Math.Min(byte.MaxValue, parentOptionalPaid + staged.OptionalPaidCountDelta);
                byte nextAmbergris = (byte)Math.Min(byte.MaxValue, parentAmbergris + staged.AmbergrisDelta);
                int nextPotionCost = parentPotionCost + staged.PotionCostDelta;
                bool isTurnSetup = staged.Action.Kind == HotActionKind.TurnSetup;
                bool endedTurn = staged.Action.Kind == HotActionKind.EndTurn || staged.Summary.Turn > parentTurn;
                byte nextActionsThisTurn = endedTurn || isTurnSetup
                    ? (byte)0
                    : (byte)Math.Min(byte.MaxValue, parentActionsThisTurn + 1);

                bool isOngoing = staged.Summary.Outcome == HotCombatOutcome.Ongoing
                    && !staged.Summary.IsDefeat
                    && !staged.Summary.IsEventDefeat;

                HotTtProbeData probe = new(staged.Hash, BuildTtQuality(
                    in staged.Summary, in policy, staged.Eval.Score, nextPotionCost, nextActionCount,
                    nextPotionMask, nextPotionCount, nextOptionalPaid, nextExplicitPotions, nextActionsThisTurn,
                    config.MaxPotionUses, config.MaxOptionalPaidPotions));

                int resolvedTtSlot = -1;
                if (isOngoing && !disableTranspositionPruning)
                {
                    HotTtResult ttResult = tt.CheckDominance(
                        in probe,
                        stagedBytes,
                        staged.Cold,
                        mainStateArena,
                        out resolvedTtSlot);
                    if (ttResult is HotTtResult.Dominated or HotTtResult.DominatedFingerprintOnly)
                    {
                        stats.TranspositionPrunes++;
                        if (ttResult == HotTtResult.DominatedFingerprintOnly)
                            stats.FingerprintOnlyTranspositionPrunes++;
                        continue;
                    }
                }

                if (isOngoing && !TryAdmitPackedState(mainStateArena, stagedBytes.Length, ref stats))
                {
                    if (mainStateArena.TotalCommittedBytes > stats.PeakPackedStateBytes)
                        stats.PeakPackedStateBytes = mainStateArena.TotalCommittedBytes;
                    return;
                }

                int choiceOffset = -1;
                if (staged.ChoiceCount > 0 && staged.ChoiceOffset >= 0)
                {
                    if (staged.ChoiceCount > HotLimits.MaxChoicesPerAction)
                    {
                        stats.CapacityExceededDrops++;
                        continue;
                    }
                    if (!nodeArena.TryAppendChoices(
                            ws.StagedChoices.AsSpan(staged.ChoiceOffset, staged.ChoiceCount),
                            out choiceOffset))
                    {
                        stats.NodeArenaLimitReached = true;
                        if (mainStateArena.TotalCommittedBytes > stats.PeakPackedStateBytes)
                            stats.PeakPackedStateBytes = mainStateArena.TotalCommittedBytes;
                        return;
                    }
                }

                HotStateHandle committedHandle = default;
                if (isOngoing)
                {
                    Span<byte> mainDst = mainStateArena.Reserve(stagedBytes.Length);
                    stagedBytes.CopyTo(mainDst);
                    committedHandle = mainStateArena.CommitReserved(stagedBytes.Length);
                }

                HotNodeFlags flags = staged.Flags;
                if (config.EndTurnOnly) flags |= HotNodeFlags.StandPat;
                if (endedTurn && staged.ChoiceCount == 0)
                    flags &= ~HotNodeFlags.HasChoiceLookahead;
                if (endedTurn) flags |= HotNodeFlags.EndedTurn;
                if (staged.ChoiceCount > 0) flags |= HotNodeFlags.HasChoice;
                if (staged.Summary.DeathSaveUseCount > 0) flags |= HotNodeFlags.HasDeathSave;
                if (staged.Summary.ForfeitsGold) flags |= HotNodeFlags.ForfeitsGold;
                if (staged.Eval.HasTheftEscaped || staged.Summary.ForfeitsGold) flags |= HotNodeFlags.TheftEscaped;
                if (!isOngoing) flags |= HotNodeFlags.IsTerminal;
                if (staged.Summary.AllGrowthTargetsSatisfied) flags |= HotNodeFlags.AllGrowthTargetsSatisfied;
                else flags &= ~HotNodeFlags.AllGrowthTargetsSatisfied;
                if (staged.Summary.AllRelicTargetsSatisfied) flags |= HotNodeFlags.AllRelicTargetsSatisfied;
                else flags &= ~HotNodeFlags.AllRelicTargetsSatisfied;

                HotSearchNode childNode = new()
                {
                    Hash = staged.Hash,
                    StructuralHash = staged.StructuralHash,
                    Score = staged.Eval.Score,
                    SubtreeHazardFlags = (byte)staged.Summary.SubtreeHazardFlags,
                    RolloutScore = (flags & HotNodeFlags.HasChoiceLookahead) != 0 ? staged.RolloutScore : 0,
                    Cold = staged.Cold,
                    StateHandle = committedHandle,
                    ParentId = parentNodeId,
                    ChoiceOffset = choiceOffset,
                    HpLost = staged.Summary.HpLost,
                    HpRecovered = staged.Summary.HpRecovered,
                    PlayerHp = staged.Summary.PlayerHp,
                    EnemyHp = staged.Summary.EnemyHpSum,
                    EnemyDistSig = staged.Eval.EnemyDistSig,
                    DeckStructSig = staged.Eval.DeckStructSig,
                    SetupScore = staged.Eval.SetupScore,
                    BoardInvestment = staged.Eval.BoardInvestment,
                    MaxDarkEvoke = staged.Eval.MaxDarkEvoke,
                    TotalPoisonAndDoom = staged.Eval.TotalPoisonAndDoom,
                    PlayerMaxHpDelta = (short)Math.Clamp(policy.InitialPlayerMaxHp - staged.Summary.PlayerMaxHp, short.MinValue, short.MaxValue),
                    PlayerBlock = (short)Math.Clamp(staged.Summary.PlayerBlock, 0, short.MaxValue),
                    EffectiveDefense = staged.Eval.EffectiveDefense,
                    OptionalityScore = staged.Eval.OptionalityScore,
                    OutstandingStolen = (short)Math.Clamp(staged.Summary.OutstandingStolen, 0, short.MaxValue),
                    GrowthHpCredit = staged.Summary.GrowthHpCredit,
                    PotionInventoryCreditHp = staged.Summary.PotionInventoryCreditHp,
                    RelicHpCredit = staged.Summary.RelicHpCredit,
                    RelicHealingHpCredit = staged.Summary.RelicHealingHpCredit,
                    RelicSatisfiedMask = staged.Summary.RelicSatisfiedMask,
                    RelicDistance = staged.Summary.RelicDistance,
                    RelicSatisfiedPriority = staged.Summary.RelicSatisfiedPriority,
                    FeedCount = staged.Summary.FeedCount,
                    CardPlayTargetProgress = staged.Summary.CardPlayTargetProgress,
                    CardPlayTargetSum = staged.Summary.CardPlayTargetSum,
                    AllCardPlayTargetsSatisfied = staged.Summary.AllCardPlayTargetsSatisfied,
                    CardPlayTargetsActive = policy.HasCardPlayTargets,
                    PotionStrategicCost = nextPotionCost,
                    DeathSaveHpRestored = (short)Math.Clamp(staged.Summary.DeathSaveHpRestored, 0, short.MaxValue),
                    PotionMask = nextPotionMask,
                    ActionCount = nextActionCount,
                    GrowthRewardCount = (ushort)Math.Clamp(staged.Summary.GrowthRewardCount, 0, ushort.MaxValue),
                    Flags = flags,
                    Action = staged.Action,
                    ChoiceCount = staged.ChoiceCount,
                    PotionCount = nextPotionCount,
                    ExplicitPotionCount = nextExplicitPotions,
                    OptionalPaidPotionCount = nextOptionalPaid,
                    AmbergrisCount = nextAmbergris,
                    AlchemizeCount = staged.Summary.AlchemizeCount,
                    EmptyPotionSlots = staged.Summary.EmptyPotionSlots,
                    Energy = (byte)Math.Clamp(staged.Summary.Energy, 0, byte.MaxValue),
                    Turn = (byte)Math.Clamp(staged.Summary.Turn, 0, byte.MaxValue),
                    ActionsThisTurn = nextActionsThisTurn,
                    AliveEnemyCount = staged.Summary.AliveEnemyCount,
                    RevivingEnemyCount = staged.Summary.RevivingEnemyCount,
                    PlayableHandCount = staged.Eval.PlayableHandCount,
                    DeathSaveUseCount = staged.Summary.DeathSaveUseCount,
                    Outcome = staged.Summary.Outcome,
                };

                int childNodeId = nodeArena.AddNode(in childNode);
                stats.CommittedChildren++;
                if (isOngoing && !disableTranspositionPruning)
                    tt.InsertAdmitted(in probe, committedHandle, staged.Cold, mainStateArena, resolvedTtSlot, childNodeId);

                bool cardTargetsSatisfied = !policy.HasCardPlayTargets || childNode.AllCardPlayTargetsSatisfied;
                if (childNode.IsVictory && cardTargetsSatisfied)
                {
                    victoriesOut.Add(childNodeId);
                }
                else if (childNode.IsVictory || childNode.IsDefeat || childNode.IsEventDefeat)
                {
                    HotRouteKey defKey = HotRouteQuality.Capture(in childNode, in policy);
                    if (HotPotionPolicy.SatisfiesHardConstraints(in defKey, in policy)
                        && (!hasBestFallback || HotRouteQuality.IsBetter(in defKey, in bestFallbackKey, in policy)))
                    {
                        hasBestFallback = true;
                        bestFallbackKey = defKey;
                        bestFallbackNodeId = childNodeId;
                    }
                }
                else if (endedTurn)
                {
                    nextTurnOut.Add(childNodeId);
                }
                else
                {
                    nextStepOut.Add(childNodeId);
                }
            }
            stats.CommittedParents++;
        }
        if (mainStateArena.TotalCommittedBytes > stats.PeakPackedStateBytes)
            stats.PeakPackedStateBytes = mainStateArena.TotalCommittedBytes;
    }

    /// <summary>
    /// Runs lightweight Stand-Pat (<c>EndTurn</c>) lookahead on selected active candidates
    /// (cached by <see cref="HotHash128"/>, executed in parallel read-only batch when <c>DOP &gt; 1</c>,
    /// with pooled scratch arrays, zero <c>mainStateArena</c> packing for terminal outcomes, TT dominance
    /// checks on ongoing children, and clean cache-hit child emission in strict <c>0..count-1</c> order).
    /// </summary>
    public void RunStandPatBatch(
        ReadOnlySpan<int> candidateIds,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        List<int> nextTurnOut,
        List<int> victoriesOut,
        ref int bestFallbackNodeId,
        ref HotRouteKey bestFallbackKey,
        ref bool hasBestFallback,
        ref HotWaveStats stats,
        CancellationToken cancellationToken,
        int maxPotionUses,
        HotTranspositionTable? tt = null,
        bool disableTranspositionPruning = false,
        bool enableStructuralDedup = false,
        bool computeStructSigs = false,
        bool relaxRunEndingOngoingHp = false,
        int maxOptionalPaidPotions = -1)
    {
        int count = candidateIds.Length;
        if (count == 0)
            return;

        EnsureStandPatCapacity(count);
        _standPatCache.EnsureCapacity(_standPatCache.Count + count);
        if (!nodeArena.TryPrepareBatch(count, 0))
        {
            stats.NodeArenaLimitReached = true;
            return;
        }
        mainStateArena.PrepareAdditionalBytes(Math.Min((long)count * HotLimits.MaxPackedStateBytes,
            PackedStateByteLimit - mainStateArena.TotalCommittedBytes));
        if (!disableTranspositionPruning)
            tt?.PrepareBatch(count);
        nextTurnOut.EnsureCapacity(nextTurnOut.Count + count);
        victoriesOut.EnsureCapacity(victoriesOut.Count + count);

        int missCount = 0;
        for (int i = 0; i < count; i++)
        {
            _standPatCandToMiss[i] = -1;
            int nodeId = candidateIds[i];
            ref readonly HotSearchNode node = ref nodeArena.GetRef(nodeId);
            if (_standPatCache.ContainsKey(node.Hash))
                continue;

            int dupMissIdx = -1;
            for (int k = 0; k < missCount; k++)
            {
                if (nodeArena.GetRef(_standPatMissNodeIds[k]).Hash == node.Hash)
                {
                    dupMissIdx = k;
                    break;
                }
            }
            if (dupMissIdx >= 0)
            {
                _standPatCandToMiss[i] = dupMissIdx;
            }
            else
            {
                _standPatCandToMiss[i] = missCount;
                _standPatMissNodeIds[missCount] = nodeId;
                missCount++;
            }
        }

        if (missCount > 0)
        {
            int workers = _maxWorkers == 1 || missCount <= 2 ? 1 : Math.Min(_maxWorkers, missCount);
            for (int w = 0; w < workers; w++)
            {
                _workspaces[w].ResetWave();
                _workspaces[w].StagingArena.PrepareAdditionalBytes(
                    (long)((missCount + workers - 1 - w) / workers) * HotLimits.MaxPackedStateBytes);
            }

            SetJob(nodeArena, mainStateArena, rules, in policy, in evalLookup, missCount, workers, cancellationToken,
                relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);
            _jobEvalMode = evalMode;
            _jobEnableStructuralDedup = enableStructuralDedup;
            _jobComputeStructSigs = computeStructSigs;
            _jobRelaxRunEndingOngoingHp = relaxRunEndingOngoingHp;
            Workers.Run(workers, _standPatWorker);

            cancellationToken.ThrowIfCancellationRequested();

            for (int w = 0; w < workers; w++)
            {
                stats.CapacityExceededDrops += _workspaces[w].WaveCapacityExceededDrops;
                stats.WorkerAllocatedBytes += _workspaces[w].WaveAllocatedBytes;
            }

            for (int m = 0; m < missCount; m++)
            {
                stats.StandPatProbes++;
                int missParentId = _standPatMissNodeIds[m];
                ref readonly HotSearchNode missParent = ref nodeArena.GetRef(missParentId);

                if (!_standPatExecuted[m])
                {
                    _standPatCache[missParent.Hash] = default;
                    continue;
                }

                ref readonly HotStagedChild staged = ref _standPatResults[m];
                int missNetPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                    missParent.PotionStrategicCost,
                    missParent.OptionalPaidPotionCount,
                    in policy);

                _standPatCache[missParent.Hash] = new HotStandPatResult(
                    Executed: true,
                    Summary: staged.Summary,
                    Eval: staged.Eval,
                    CachedNetPotionCostCenti: missNetPotionCostCenti,
                    CommittedHandle: default,
                    Cold: staged.Cold,
                    Hash: staged.Hash,
                    StructuralHash: staged.StructuralHash,
                    TookExtraTurn: (staged.Flags & HotNodeFlags.TookExtraTurn) != 0);
            }
        }

        // Strict deterministic 0..count-1 emission covering both fresh misses and cache hits.
        for (int i = 0; i < count; i++)
        {
            int parentId = candidateIds[i];
            ref readonly HotSearchNode parent = ref nodeArena.GetRef(parentId);
            if (!_standPatCache.TryGetValue(parent.Hash, out HotStandPatResult cached) || !cached.Executed)
                continue;

            HotFastSummary summary = cached.Summary;
            HotEvalFeatures eval = cached.Eval;
            bool isOngoing = summary.Outcome == HotCombatOutcome.Ongoing
                && !summary.IsDefeat
                && !summary.IsEventDefeat;

            ushort nextActionCount = (ushort)Math.Min(ushort.MaxValue, parent.ActionCount + 1);
            HotStateHandle committed = default;

            HotTtProbeData standPatProbe = default;
            int resolvedStandPatTtSlot = -1;
            if (isOngoing)
            {
                ReadOnlySpan<byte> packedBytes;
                bool alreadyPackedInMain = cached.CommittedHandle.Length > 0;
                if (alreadyPackedInMain)
                {
                    packedBytes = mainStateArena.GetSpan(cached.CommittedHandle);
                }
                else
                {
                    int missIdx = _standPatCandToMiss[i];
                    if (missIdx < 0)
                        continue;
                    packedBytes = _workspaces[_standPatOwnerWs[missIdx]].StagingArena.GetSpan(_standPatResults[missIdx].StagedHandle);
                }

                int parentNetPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                    parent.PotionStrategicCost,
                    parent.OptionalPaidPotionCount,
                    in policy);
                if (parentNetPotionCostCenti != cached.CachedNetPotionCostCenti)
                {
                    HotExpansionWorkspace evalWs = _workspaces[0];
                    HotStatePacker.Unpack(packedBytes, ref evalWs.WorkingState);
                    HotEvaluator.EvaluateState(
                        in evalWs.WorkingState,
                        cached.Cold,
                        rules,
                        in policy,
                        in evalLookup,
                        in summary,
                        parentNetPotionCostCenti,
                        nextActionCount,
                        evalMode,
                        out eval,
                        computeStructSigs: computeStructSigs,
                        relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);
                }

                standPatProbe = new(cached.Hash, BuildTtQuality(
                    in summary, in policy, eval.Score, parent.PotionStrategicCost, nextActionCount, parent.PotionMask,
                    parent.PotionCount, parent.OptionalPaidPotionCount, parent.ExplicitPotionCount, 0, maxPotionUses, maxOptionalPaidPotions));

                if (tt != null && !disableTranspositionPruning)
                {
                    HotTtResult ttResult = tt.CheckDominance(
                        in standPatProbe,
                        packedBytes,
                        cached.Cold,
                        mainStateArena,
                        out resolvedStandPatTtSlot);
                    if (ttResult is HotTtResult.Dominated or HotTtResult.DominatedFingerprintOnly)
                    {
                        stats.TranspositionPrunes++;
                        if (ttResult == HotTtResult.DominatedFingerprintOnly)
                            stats.FingerprintOnlyTranspositionPrunes++;
                        continue;
                    }
                }

                if (alreadyPackedInMain)
                {
                    committed = cached.CommittedHandle;
                }
                else
                {
                    if (!TryAdmitPackedState(mainStateArena, packedBytes.Length, ref stats))
                        return;

                    Span<byte> mainDst = mainStateArena.Reserve(packedBytes.Length);
                    packedBytes.CopyTo(mainDst);
                    committed = mainStateArena.CommitReserved(packedBytes.Length);
                    _standPatCache[parent.Hash] = cached with { CommittedHandle = committed };
                }
            }

            HotNodeFlags standPatFlags = HotNodeFlags.EndedTurn | HotNodeFlags.StandPat
                | (cached.TookExtraTurn ? HotNodeFlags.TookExtraTurn : HotNodeFlags.None)
                | (!isOngoing ? HotNodeFlags.IsTerminal : HotNodeFlags.None);
            if (summary.DeathSaveUseCount > 0) standPatFlags |= HotNodeFlags.HasDeathSave;
            if (summary.ForfeitsGold) standPatFlags |= HotNodeFlags.ForfeitsGold;
            if (eval.HasTheftEscaped || summary.ForfeitsGold) standPatFlags |= HotNodeFlags.TheftEscaped;
            if (summary.AllGrowthTargetsSatisfied) standPatFlags |= HotNodeFlags.AllGrowthTargetsSatisfied;
            if (summary.AllRelicTargetsSatisfied) standPatFlags |= HotNodeFlags.AllRelicTargetsSatisfied;

            HotSearchNode childNode = new()
            {
                Hash = cached.Hash,
                StructuralHash = cached.StructuralHash,
                Score = eval.Score,
                SubtreeHazardFlags = (byte)summary.SubtreeHazardFlags,
                RolloutScore = 0,
                Cold = cached.Cold,
                StateHandle = committed,
                ParentId = parentId,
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
                PotionStrategicCost = parent.PotionStrategicCost,
                DeathSaveHpRestored = (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
                PotionMask = parent.PotionMask,
                ActionCount = nextActionCount,
                GrowthRewardCount = (ushort)Math.Clamp(summary.GrowthRewardCount, 0, ushort.MaxValue),
                Flags = standPatFlags,
                Action = HotAction.EndTurn(),
                ChoiceCount = 0,
                PotionCount = parent.PotionCount,
                ExplicitPotionCount = parent.ExplicitPotionCount,
                OptionalPaidPotionCount = parent.OptionalPaidPotionCount,
                AmbergrisCount = parent.AmbergrisCount,
                AlchemizeCount = summary.AlchemizeCount,
                EmptyPotionSlots = summary.EmptyPotionSlots,
                Energy = (byte)Math.Clamp(summary.Energy, 0, byte.MaxValue),
                Turn = (byte)Math.Clamp(summary.Turn, 0, byte.MaxValue),
                ActionsThisTurn = 0,
                AliveEnemyCount = summary.AliveEnemyCount,
                RevivingEnemyCount = summary.RevivingEnemyCount,
                PlayableHandCount = eval.PlayableHandCount,
                DeathSaveUseCount = summary.DeathSaveUseCount,
                Outcome = summary.Outcome,
            };

            int childId = nodeArena.AddNode(in childNode);
            if (isOngoing && tt != null && !disableTranspositionPruning)
                tt.InsertAdmitted(in standPatProbe, committed, cached.Cold, mainStateArena, resolvedStandPatTtSlot, childId);
            bool cardTargetsSatisfied = !policy.HasCardPlayTargets || childNode.AllCardPlayTargetsSatisfied;
            if (childNode.IsVictory && cardTargetsSatisfied)
            {
                victoriesOut.Add(childId);
            }
            else if (childNode.IsVictory || childNode.IsDefeat || childNode.IsEventDefeat)
            {
                HotRouteKey key = HotRouteQuality.Capture(in childNode, in policy);
                if (HotPotionPolicy.SatisfiesHardConstraints(in key, in policy)
                    && (!hasBestFallback || HotRouteQuality.IsBetter(in key, in bestFallbackKey, in policy)))
                {
                    hasBestFallback = true;
                    bestFallbackKey = key;
                    bestFallbackNodeId = childId;
                }
            }
            else
            {
                nextTurnOut.Add(childId);
            }
        }

        for (int m = 0; m < missCount; m++)
            _standPatResults[m].Cold = null;
    }

    private void EnsureStandPatCapacity(int required)
    {
        if (required <= _standPatResults.Length)
            return;
        int next = _standPatResults.Length;
        while (next < required)
            next <<= 1;
        _standPatResults = new HotStagedChild[next];
        _standPatExecuted = new bool[next];
        _standPatOwnerWs = new int[next];
        _standPatMissNodeIds = new int[next];
        _standPatCandToMiss = new int[next];
    }

    private static bool RunSingleStandPat(
        HotExpansionWorkspace ws,
        int parentNodeId,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        bool enableStructuralDedup,
        bool computeStructSigs,
        bool relaxRunEndingOngoingHp,
        out HotStagedChild staged)
    {
        ref readonly HotSearchNode parent = ref nodeArena.GetRef(parentNodeId);
        HotStatePacker.Unpack(mainStateArena.GetSpan(parent.StateHandle), ref ws.WorkingState);
        AssignDeterministicCardUids(ref ws.WorkingState);
        int parentPlayerTurn = ws.WorkingState.PlayerTurnNumber;
        int parentRound = ws.WorkingState.RoundNumber;
        HotColdSidecar? cold = parent.Cold;

        HotStepResult res;
        try
        {
            res = HotCombatEngine.Step(
                ref ws.WorkingState,
                ref cold,
                rules,
                ws.Scratch,
                HotAction.EndTurn(),
                default);
        }
        catch (HotCapacityExceededException)
        {
            ws.WaveCapacityExceededDrops++;
            staged = default;
            return false;
        }

        if (!res.Executed || res.NeedsChoice)
        {
            staged = default;
            return false;
        }

        if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
            && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
        {
            staged = default;
            return false;
        }

        int packedSize = HotStatePacker.ComputePackedSize(in ws.WorkingState);
        Span<byte> dst = ws.StagingArena.Reserve(packedSize);
        int written = HotStatePacker.Pack(ref ws.WorkingState, ref cold, dst, canonicalize: true);
        HotStateHandle handle = ws.StagingArena.CommitReserved(written);
        ReadOnlySpan<byte> packedSpan = ws.StagingArena.GetSpan(handle);
        HotHash128 hash = HotHash.ComputeHash(packedSpan, cold);
        ulong structHash = enableStructuralDedup ? HotHash.ComputeStructuralHash(packedSpan, cold) : 0UL;

        HotSubtreeHazardFlags parentHazards = (HotSubtreeHazardFlags)parent.SubtreeHazardFlags;
        bool allowLazyStandPatInherit = policy.CanSubtreeBecomeBounded
            && parentHazards == HotSubtreeHazardFlags.Scanned
            && ws.WorkingState.CombatGeneratedPotionMask == 0;
        HotFastSummary summary = HotEvaluator.ExtractStage1(
            in ws.WorkingState, in policy, cold, rules, parentHazards, allowLazyStandPatInherit);
        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            parent.PotionStrategicCost,
            parent.OptionalPaidPotionCount,
            in policy);

        HotEvaluator.EvaluateState(
            in ws.WorkingState,
            cold,
            rules,
            in policy,
            in evalLookup,
            in summary,
            netPotionCostCenti,
            parent.ActionCount + 1,
            evalMode,
            out HotEvalFeatures eval,
            computeStructSigs: computeStructSigs,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);

        bool tookExtraTurn = ws.WorkingState.PlayerTurnNumber > parentPlayerTurn
            && ws.WorkingState.RoundNumber == parentRound;
        staged = new HotStagedChild
        {
            StagedHandle = handle,
            Cold = cold,
            Hash = hash,
            StructuralHash = structHash,
            Summary = summary,
            Eval = eval,
            ChoiceOffset = -1,
            Action = HotAction.EndTurn(),
            ChoiceCount = 0,
            Flags = HotNodeFlags.EndedTurn | HotNodeFlags.StandPat
                | (tookExtraTurn ? HotNodeFlags.TookExtraTurn : HotNodeFlags.None),
        };
        return true;
    }

    private static void ExpandSingleParent(
        HotExpansionWorkspace ws,
        int parentNodeId,
        HotNodeArena nodeArena,
        PackedStateArena mainStateArena,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent)
    {
        ref readonly HotSearchNode parent = ref nodeArena.GetRef(parentNodeId);
        if (parent.IsTerminal)
            return;

        HotStatePacker.Unpack(mainStateArena.GetSpan(parent.StateHandle), ref ws.ParentState);
        HotColdSidecar? parentCold = parent.Cold;

        bool allowPaidNow = config.AllowPaidOptionalPotions
            && (config.MinPaidPotionTurn <= 0 || ws.ParentState.PlayerTurnNumber >= config.MinPaidPotionTurn)
            && (config.MaxOptionalPaidPotions < 0
                || parent.OptionalPaidPotionCount < config.MaxOptionalPaidPotions
                || HotPotionPolicy.CanUseEntropicGeneratedBeyondPaidCap(
                    in ws.ParentState, parent.PotionMask, in policy, config.MaxOptionalPaidPotions));
        bool allowPotions = (allowPaidNow || config.AllowZeroCostOptionalPotions || config.AllowForcedPotions)
            && (config.MaxPotionUses < 0 || parent.ExplicitPotionCount < config.MaxPotionUses);
        bool canPlayMoreThisTurn = parent.ActionsThisTurn < HotBeamRetention.MaxActionsPerTurn;

        ulong duplicateHandMask = canPlayMoreThisTurn && !config.DisableDuplicateHandPruning
            ? ComputeDuplicateHandMask(in ws.ParentState, parentCold)
            : 0UL;

        AssignDeterministicCardUids(ref ws.ParentState);

        int actionCount;
        if (config.EndTurnOnly)
        {
            if (HotCombatEngine.HasPendingTurnSetup(in ws.ParentState))
                return;
            ws.ActionBuf[0] = HotAction.EndTurn();
            actionCount = 1;
        }
        else
        {
            try
            {
                actionCount = HotCombatEngine.EnumerateLegalActions(
                    in ws.ParentState, parentCold, rules, ws.ActionBuf,
                    policy.NeverPlayCardDefIds, includePotions: allowPotions);
            }
            catch (HotCapacityExceededException)
            {
                ws.WaveCapacityExceededDrops++;
                return;
            }

            if (actionCount == ws.ActionBuf.Length && ws.ActionBuf[actionCount - 1].Kind != HotActionKind.EndTurn)
            {
                ws.WaveBranchTruncations++;
                RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: false);
            }
        }

        // Pre-compute duplicate unprotected potion slot mask (only expand lowest-index slot of identical
        // (PotionDefId, IsGenerated, IsForced) potions!).
        ushort duplicatePotionSlotMask = allowPotions
            ? ComputeDuplicatePotionSlotMask(
                in ws.ParentState,
                rules,
                rootPotionCosts,
                in policy,
                in config,
                allowPaidNow,
                parent.ExplicitPotionCount,
                parent.OptionalPaidPotionCount,
                parent.PotionStrategicCost,
                parent.PotionMask)
            : (ushort)0;

        // Distinct-card-first capping with smart target & card priority ordering when branch count exceeds cap:
        // ranks enemy targets per attack (lethal -> summoner -> highest incoming -> lowest effective HP -> slot)
        // and prioritizes lethal / 0-cost / energy / draw / power cards so rightmost/key cards are never dropped.
        Span<byte> keepPlayCardAction = stackalloc byte[256];
        bool filterPlayCards = false;
        if (canPlayMoreThisTurn && config.MaxCardBranchesPerNode > 0 && actionCount > config.MaxCardBranchesPerNode)
        {
            filterPlayCards = BuildDistinctCardFirstMask(
                in ws.ParentState,
                parentCold,
                rules,
                in evalLookup,
                ws.ActionBuf.AsSpan(0, actionCount),
                duplicateHandMask,
                config.MaxCardBranchesPerNode,
                keepPlayCardAction);
            if (filterPlayCards)
            {
                ws.WaveBranchTruncations++;
                RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: false);
            }
        }

        int cardBranchesEmitted = 0;
        bool parentDropRecordedFull = false;
        bool parentDropRecordedPaid = false;

        for (int a = 0; a < actionCount; a++)
        {
            HotAction action = ws.ActionBuf[a];

            if (action.Kind == HotActionKind.TurnSetup)
            {
                try
                {
                    ExpandActionWithChoices(
                        ws,
                        in parent,
                        parentCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent,
                        action,
                        potionCostDelta: 0,
                        potionSlotBit: 0,
                        optionalPaidCountDelta: 0,
                        explicitPotionDelta: 0,
                        ambergrisDelta: 0);
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                }
                continue;
            }

            if (action.Kind == HotActionKind.EndTurn)
            {
                if (!config.AllowEndTurn)
                    continue;
                try
                {
                    ExpandEndTurnAction(
                        ws,
                        in parent,
                        parentCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent);
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                }
                continue;
            }

            if (action.Kind == HotActionKind.PlayCard)
            {
                byte handIdx = action.SlotOrHandIdx;
                if (handIdx < 64 && (duplicateHandMask & (1UL << handIdx)) != 0)
                {
                    ws.WaveDuplicateCardsPruned++;
                    ws.PoisonWaveDroppedBounds();
                    continue;
                }
                if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue && handIdx < ws.ParentState.HandCount)
                {
                    ref readonly HotCard playCard = ref ws.ParentState.Cards[handIdx];
                    if (playCard.CardDefId < rules.Cards.Length
                        && rules.Cards[playCard.CardDefId].CardId == HotCustomCardId.BrightestFlame)
                    {
                        int flameCost = HotCombatEngine.GetNamedVarInt(in playCard, rules.Cards[playCard.CardDefId], "MaxHp", 2);
                        if (!policy.AllowsBrightestFlame(ws.ParentState.BrightestFlameMaxHpSpent + flameCost))
                            continue;
                    }
                }
                if (!canPlayMoreThisTurn)
                {
                    ws.WaveActionLimitTruncations++;
                    if (!parentDropRecordedFull)
                    {
                        parentDropRecordedFull = true;
                        RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: false);
                    }
                    continue;
                }
                if (filterPlayCards)
                {
                    if ((uint)a >= (uint)keepPlayCardAction.Length || keepPlayCardAction[a] == 0)
                        continue;
                }
                else if (config.MaxCardBranchesPerNode > 0 && cardBranchesEmitted >= config.MaxCardBranchesPerNode)
                {
                    ws.WaveBranchTruncations++;
                    if (!parentDropRecordedFull)
                    {
                        parentDropRecordedFull = true;
                        RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: false);
                    }
                    continue;
                }

                cardBranchesEmitted++;
                try
                {
                    ExpandActionWithChoices(
                        ws,
                        in parent,
                        parentCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent,
                        action,
                        potionCostDelta: 0,
                        potionSlotBit: 0,
                        optionalPaidCountDelta: 0,
                        explicitPotionDelta: 0,
                        ambergrisDelta: 0);
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                }
            }
            else if (action.Kind == HotActionKind.UsePotion)
            {
                int slot = action.SlotOrHandIdx;
                if ((uint)slot >= (uint)ws.ParentState.PotionSlotCount || (uint)slot >= HotLimits.MaxPotions)
                    continue;
                if ((duplicatePotionSlotMask & (ushort)(1 << slot)) != 0)
                    continue;

                ushort pDefId = ws.ParentState.Potions[slot];
                if (!HotPotionPolicy.TryClassifyPotionUseForPass(
                        in ws.ParentState,
                        slot,
                        pDefId,
                        rules,
                        rootPotionCosts,
                        in policy,
                        allowPaidNow,
                        config.AllowZeroCostOptionalPotions,
                        config.AllowForcedPotions,
                        parent.ExplicitPotionCount,
                        config.MaxPotionUses,
                        out _,
                        out bool isForced,
                        out short optionalPaidCostDelta,
                        out byte optionalPaidCountDelta,
                        out ushort rootPotionSlotBit,
                        parent.OptionalPaidPotionCount,
                        config.MaxOptionalPaidPotions,
                        parent.PotionStrategicCost,
                        config.MaxOptionalPotionStrategicCost,
                        parent.PotionMask))
                {
                    continue;
                }

                HotPotionDef pDef = rules.Potions[pDefId];
                if (!config.DisableNoOpPotionPruning
                    && HotPotionPolicy.IsProvableNoOpPotionUse(
                        in ws.ParentState, pDef, isForced, in policy, rules, parent.ExplicitPotionCount))
                {
                    ws.WaveNoOpPotionsPruned++;
                    ws.PoisonWaveDroppedBounds();
                    continue;
                }
                if (!canPlayMoreThisTurn)
                {
                    ws.WaveActionLimitTruncations++;
                    bool paidOnly = optionalPaidCountDelta > 0;
                    if (!paidOnly)
                    {
                        if (!parentDropRecordedFull)
                        {
                            parentDropRecordedFull = true;
                            RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: false);
                        }
                    }
                    else if (!parentDropRecordedFull && !parentDropRecordedPaid)
                    {
                        parentDropRecordedPaid = true;
                        RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: true);
                    }
                    continue;
                }

                byte isAmbergris = HotPotionPolicy.ResolvePotionId(pDef) == HotCustomPotionId.Ambergris
                    ? (byte)1
                    : (byte)0;

                try
                {
                    ExpandActionWithChoices(
                        ws,
                        in parent,
                        parentCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent,
                        action,
                        potionCostDelta: optionalPaidCostDelta,
                        potionSlotBit: rootPotionSlotBit,
                        optionalPaidCountDelta: optionalPaidCountDelta,
                        explicitPotionDelta: 1,
                        ambergrisDelta: isAmbergris, rootPotionCosts: rootPotionCosts);
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                }
            }
        }
    }

    /// <summary>
    /// Selects up to <paramref name="maxCardBranches"/> non-duplicate <see cref="HotActionKind.PlayCard"/>
    /// indices in round-robin order by per-hand-card smart target rank (lethal -&gt; summoner -&gt; highest
    /// incoming intent -&gt; lowest effective HP -&gt; deterministic slot ASC) and per-card impact priority
    /// (lethal -&gt; 0-cost / energy / draw / power / block / Weak-or-debuff -&gt; setup weight -&gt; lower cost).
    /// Zero heap allocation, 100% deterministic. Returns <c>false</c> when total non-duplicate PlayCard actions
    /// do not exceed the cap.
    /// </summary>
    private static bool BuildDistinctCardFirstMask(
        in CombatHotState state,
        HotColdSidecar? cold,
        HotRules rules,
        in HotEvalLookup evalLookup,
        ReadOnlySpan<HotAction> actions,
        ulong duplicateHandMask,
        int maxCardBranches,
        Span<byte> keepMask)
    {
        int count = Math.Min(actions.Length, keepMask.Length);
        Span<byte> actionRank = stackalloc byte[256];
        int nonDupPlayCardCount = 0;

        for (int a = 0; a < count; a++)
        {
            HotAction act = actions[a];
            if (act.Kind != HotActionKind.PlayCard)
            {
                actionRank[a] = byte.MaxValue;
                continue;
            }

            byte handIdx = act.SlotOrHandIdx;
            if (handIdx < 64 && (duplicateHandMask & (1UL << handIdx)) != 0)
            {
                actionRank[a] = byte.MaxValue;
                continue;
            }

            actionRank[a] = 0;
            nonDupPlayCardCount++;
        }

        if (nonDupPlayCardCount <= maxCardBranches)
            return false;

        // 1. Precompute per-enemy effective HP, incoming intent damage, and summoner/leader flag on stack.
        int rosterCount = Math.Min((int)state.RosterCount, HotLimits.MaxEnemies);
        Span<int> enemyEffHp = stackalloc int[HotLimits.MaxEnemies];
        Span<int> enemyIncoming = stackalloc int[HotLimits.MaxEnemies];
        Span<byte> enemyIsSummoner = stackalloc byte[HotLimits.MaxEnemies];
        Span<byte> enemyIsMinion = stackalloc byte[HotLimits.MaxEnemies];
        enemyEffHp.Clear();
        enemyIncoming.Clear();
        enemyIsSummoner.Clear();
        enemyIsMinion.Clear();

        ushort waterfallGiantDefId = rules.GetMonsterDefId(HotMonsterId.WaterfallGiant);
        bool anyAliveMinion = false;
        int minAliveEnemyEffHp = int.MaxValue;
        for (int r = 0; r < rosterCount; r++)
        {
            int e = state.ActiveEnemyRoster[r];
            ref readonly HotEnemy enemy = ref state.Enemies[e];
            if ((enemy.Vital.Flags & HotCreatureFlags.Alive) == 0)
                continue;

            int progressHp = HotRouteQuality.EnemyHpForProgress(in enemy, waterfallGiantDefId);
            int effHp = progressHp > 0 ? progressHp + Math.Max(0, enemy.Vital.Block) : 0;
            enemyEffHp[e] = effHp;
            if (effHp > 0 && effHp < minAliveEnemyEffHp)
                minAliveEnemyEffHp = effHp;

            if (HotCombatEngine.GetPowerAmountById(in state, rules, (byte)(3 + e), HotPowerId.MinionPower) > 0)
            {
                enemyIsMinion[e] = 1;
                anyAliveMinion = true;
            }

            if (enemy.SteamPhase == 2)
                enemyIncoming[e] = enemy.AiRegs[1];
            else if (enemy.SteamPhase == 0 && enemy.MonsterDefId > 0 && enemy.MonsterDefId < rules.Monsters.Length)
            {
                HotMonsterDef mDef = rules.Monsters[enemy.MonsterDefId];
                if (mDef.MachineIndex >= 0 && mDef.MachineIndex < rules.MonsterMachines.Length)
                {
                    HotMonsterMachine machine = rules.MonsterMachines[mDef.MachineIndex];
                    if (enemy.CurrentMoveNode >= 0 && enemy.CurrentMoveNode < machine.Nodes.Length)
                    {
                        HotMonsterNode node = machine.Nodes[enemy.CurrentMoveNode];
                        if (node.IsMove)
                        {
                            int dmg = 0;
                            if (node.Attacks.Length > 0)
                            {
                                for (int k = 0; k < node.Attacks.Length; k++)
                                {
                                    HotMonsterAttack atk = node.Attacks[k];
                                    if (atk.Repeats > 0 && atk.BaseDamage > 0)
                                        dmg += atk.BaseDamage * atk.Repeats;
                                }
                            }
                            else if (node.BaseDamage > 0)
                            {
                                dmg = node.BaseDamage * Math.Max(1, node.Repeats);
                            }
                            enemyIncoming[e] = dmg;

                            if (!string.IsNullOrEmpty(node.MoveId)
                                && (node.MoveId.Contains("SUMMON", StringComparison.OrdinalIgnoreCase)
                                    || node.MoveId.Contains("SPAWN", StringComparison.OrdinalIgnoreCase)
                                    || node.MoveId.Contains("REVIVE", StringComparison.OrdinalIgnoreCase)
                                    || node.MoveId.Contains("REBIRTH", StringComparison.OrdinalIgnoreCase)))
                            {
                                enemyIsSummoner[e] = 1;
                            }
                        }
                    }
                }
            }
        }

        if (anyAliveMinion)
        {
            for (int r = 0; r < rosterCount; r++)
            {
                int e = state.ActiveEnemyRoster[r];
                if ((state.Enemies[e].Vital.Flags & HotCreatureFlags.Alive) != 0 && enemyIsMinion[e] == 0)
                    enemyIsSummoner[e] = 1;
            }
        }

        // 2. Compute per-hand-card estimated damage and intrinsic card priority on stack.
        int handCount = Math.Min((int)state.HandCount, 64);
        int playerStrength = HotCombatEngine.GetPowerAmountById(in state, rules, ownerSlot: 0, HotPowerId.StrengthPower);
        HotCardRoleFlags[]? cardRoles = evalLookup.CardRoles;
        Span<int> cardEstDmg = stackalloc int[64];
        Span<int> cardPriority = stackalloc int[64];
        cardEstDmg.Clear();
        cardPriority.Clear();

        for (int h = 0; h < handCount; h++)
        {
            if ((duplicateHandMask & (1UL << h)) != 0)
                continue;

            ref readonly HotCard card = ref state.Cards[h];
            if (card.CardDefId == 0 || card.CardDefId >= rules.Cards.Length)
                continue;

            HotCardDef def = rules.Cards[card.CardDefId];
            HotCardRoleFlags roleFlags = cardRoles != null && (uint)card.CardDefId < (uint)cardRoles.Length
                ? cardRoles[card.CardDefId]
                : HotCardRoleFlags.None;
            int effCost = HotCombatEngine.GetEffectiveEnergyCost(in state, in card, cold, rules, isInPlayablePile: true);

            int prio = Math.Max(0, 40 - Math.Max(0, effCost) * 10);
            if (effCost == 0 && card.BaseStarCost <= 0)
                prio += 400;
            if (def.Type == CardType.Power)
                prio += 250;
            if (def.SetupWeight > 0)
                prio += Math.Min(150, def.SetupWeight * 15);
            if (def.GainsBlock || def.IsDefendTag)
                prio += 150;

            bool hasDraw;
            bool hasEnergy;
            bool hasWeakOrDebuff;
            HotRolloutCardMeta[]? cardMeta = evalLookup.RolloutCardMeta;
            if (cardMeta != null && (uint)card.CardDefId < (uint)cardMeta.Length)
            {
                HotRolloutCardMetaFlags mf = cardMeta[card.CardDefId].Flags;
                hasDraw = (mf & HotRolloutCardMetaFlags.OpHasDraw) != 0;
                hasEnergy = (mf & HotRolloutCardMetaFlags.OpHasEnergy) != 0;
                hasWeakOrDebuff = (roleFlags & (HotCardRoleFlags.AppliesWeak | HotCardRoleFlags.HasEnemyDebuff)) != 0
                    || (mf & HotRolloutCardMetaFlags.OpHasEnemyDebuff) != 0;
            }
            else
            {
                hasDraw = false;
                hasEnergy = false;
                hasWeakOrDebuff = (roleFlags & (HotCardRoleFlags.AppliesWeak | HotCardRoleFlags.HasEnemyDebuff)) != 0;
                int opEnd = Math.Min(rules.EffectOps.Length, def.OpStart + def.OpCount);
                for (int op = def.OpStart; op < opEnd; op++)
                {
                    HotCardOpKind kind = rules.EffectOps[op].Op;
                    if (kind == HotCardOpKind.Draw)
                        hasDraw = true;
                    else if (kind is HotCardOpKind.GainEnergy or HotCardOpKind.GainStars)
                        hasEnergy = true;
                    else if (kind is HotCardOpKind.ApplyPowerTarget or HotCardOpKind.ApplyPowerAllEnemies)
                        hasWeakOrDebuff = true;
                }
            }
            if (hasEnergy)
                prio += 350;
            if (hasDraw)
                prio += 300;
            if (hasWeakOrDebuff)
                prio += 120;

            if (def.Type == CardType.Attack)
            {
                int baseDmg = def.GetDamage(card.UpgradeLevel, card.Var0Delta);
                int hits = def.GetHits(card.UpgradeLevel);
                int perHit = Math.Max(0, baseDmg + playerStrength);
                int totalDmg = perHit * hits;
                cardEstDmg[h] = totalDmg;
            }

            cardPriority[h] = prio;
        }

        // 3. Score each PlayCard action's target (lethal -> summoner -> highest incoming -> lowest eff HP -> slot ASC)
        //    and promote cards that have a lethal play.
        Span<long> targetKey = stackalloc long[256];
        Span<byte> cardHasLethal = stackalloc byte[64];
        targetKey.Clear();
        cardHasLethal.Clear();

        for (int a = 0; a < count; a++)
        {
            if (actionRank[a] == byte.MaxValue)
                continue;

            HotAction act = actions[a];
            byte h = act.SlotOrHandIdx;
            int estDmg = h < 64 ? cardEstDmg[h] : 0;
            sbyte tSlot = act.TargetEnemySlot;

            if (tSlot >= 0 && tSlot < HotLimits.MaxEnemies)
            {
                int effHp = enemyEffHp[tSlot];
                bool isLethal = estDmg > 0 && effHp > 0 && estDmg >= effHp;
                if (isLethal && h < 64)
                    cardHasLethal[h] = 1;

                bool isSummoner = enemyIsSummoner[tSlot] != 0;
                int incoming = Math.Clamp(enemyIncoming[tSlot], 0, 10_000);
                int invEffHp = Math.Clamp(10_000 - effHp, 0, 10_000);
                int invSlot = Math.Clamp(63 - tSlot, 0, 63);
                targetKey[a] = ((isLethal ? 1L : 0L) << 44)
                    | ((isSummoner ? 1L : 0L) << 43)
                    | ((long)incoming << 24)
                    | ((long)invEffHp << 8)
                    | (uint)invSlot;
            }
            else if (estDmg > 0 && minAliveEnemyEffHp < int.MaxValue && estDmg >= minAliveEnemyEffHp && h < 64)
            {
                cardHasLethal[h] = 1;
                targetKey[a] = 1L << 44;
            }
        }

        for (int h = 0; h < handCount; h++)
        {
            if (cardHasLethal[h] != 0)
                cardPriority[h] += 1000;
        }

        // 4. Compute exact per-hand-card target rank (0 = best target for that card, 1 = 2nd best, ...).
        int maxRank = 0;
        for (int a = 0; a < count; a++)
        {
            if (actionRank[a] == byte.MaxValue)
                continue;

            byte h = actions[a].SlotOrHandIdx;
            long keyA = targetKey[a];
            int rank = 0;
            for (int b = 0; b < count; b++)
            {
                if (b == a || actionRank[b] == byte.MaxValue || actions[b].SlotOrHandIdx != h)
                    continue;
                long keyB = targetKey[b];
                if (keyB > keyA || (keyB == keyA && b < a))
                    rank++;
            }
            actionRank[a] = (byte)Math.Min(254, rank);
            if (rank > maxRank)
                maxRank = rank;
        }

        // 5. Round-robin by targetRank, prioritizing lethal/0-cost/energy/draw/power cards within each rank.
        keepMask[..count].Clear();
        Span<int> rankOrder = stackalloc int[256];
        int remaining = maxCardBranches;

        for (int targetRank = 0; targetRank <= maxRank && remaining > 0; targetRank++)
        {
            int rankCount = 0;
            for (int a = 0; a < count; a++)
            {
                if (actionRank[a] == targetRank)
                    rankOrder[rankCount++] = a;
            }

            if (rankCount <= remaining)
            {
                for (int i = 0; i < rankCount; i++)
                    keepMask[rankOrder[i]] = 1;
                remaining -= rankCount;
                continue;
            }

            for (int i = 1; i < rankCount; i++)
            {
                int keyIdx = rankOrder[i];
                byte keyH = actions[keyIdx].SlotOrHandIdx;
                int keyPrio = keyH < 64 ? cardPriority[keyH] : 0;
                long keyTgt = targetKey[keyIdx];
                int j = i - 1;
                while (j >= 0)
                {
                    int prevIdx = rankOrder[j];
                    byte prevH = actions[prevIdx].SlotOrHandIdx;
                    int prevPrio = prevH < 64 ? cardPriority[prevH] : 0;
                    long prevTgt = targetKey[prevIdx];
                    if (prevPrio > keyPrio
                        || (prevPrio == keyPrio && (prevTgt > keyTgt || (prevTgt == keyTgt && prevIdx < keyIdx))))
                    {
                        break;
                    }
                    rankOrder[j + 1] = prevIdx;
                    j--;
                }
                rankOrder[j + 1] = keyIdx;
            }

            for (int i = 0; i < remaining; i++)
                keepMask[rankOrder[i]] = 1;
            remaining = 0;
        }

        return true;
    }

    /// <summary>
    /// Deduplicates identical allowed potions across slots by <c>(PotionDefId, IsGenerated, IsForced)</c>,
    /// expanding only the lowest-index slot in each equivalence class.
    /// </summary>
    private static ushort ComputeDuplicatePotionSlotMask(
        in CombatHotState s,
        HotRules rules,
        short[] rootPotionCosts,
        in HotSearchPolicy policy,
        in HotWaveExpansionConfig config,
        bool allowPaidNow,
        int currentExplicitPotionCount,
        int currentOptionalPaidPotionCount = 0,
        int currentPotionStrategicCost = 0,
        ushort currentPotionMask = 0)
    {
        int slotCount = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        if (slotCount <= 1)
            return 0;

        Span<ushort> seenDef = stackalloc ushort[HotLimits.MaxPotions];
        Span<byte> seenFlags = stackalloc byte[HotLimits.MaxPotions];
        Span<short> seenCost = stackalloc short[HotLimits.MaxPotions];
        int seenCount = 0;
        ushort dupMask = 0;

        for (int slot = 0; slot < slotCount; slot++)
        {
            ushort defId = s.Potions[slot];
            if (defId == 0 || defId >= rules.Potions.Length)
                continue;

            if (!HotPotionPolicy.TryClassifyPotionUseForPass(
                    in s,
                    slot,
                    defId,
                    rules,
                    rootPotionCosts,
                    in policy,
                    allowPaidNow,
                    config.AllowZeroCostOptionalPotions,
                    config.AllowForcedPotions,
                    currentExplicitPotionCount,
                    config.MaxPotionUses,
                    out bool isGenerated,
                    out bool isForced,
                    out short costDelta,
                    out _,
                    out _,
                    currentOptionalPaidPotionCount,
                    config.MaxOptionalPaidPotions,
                    currentPotionStrategicCost,
                    config.MaxOptionalPotionStrategicCost,
                    currentPotionMask))
            {
                continue;
            }

            byte flags = (byte)((isGenerated ? 1 : 0) | (isForced ? 2 : 0));
            bool duplicate = false;
            for (int k = 0; k < seenCount; k++)
            {
                if (seenDef[k] == defId && seenFlags[k] == flags && seenCost[k] == costDelta)
                {
                    duplicate = true;
                    break;
                }
            }

            if (duplicate)
            {
                dupMask |= (ushort)(1 << slot);
            }
            else
            {
                seenDef[seenCount] = defId;
                seenFlags[seenCount] = flags;
                seenCost[seenCount] = costDelta;
                seenCount++;
            }
        }

        return dupMask;
    }

    private static void ExpandEndTurnAction(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotColdSidecar? parentCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent)
    {
        CombatHotState.CopyLiveFrom(in ws.ParentState, ref ws.EndTurnPrefixState);
        HotColdSidecar? prefixCold = parentCold;

        HotStepResult preRes = HotCombatEngine.StepEndTurnBeforePlayerStart(
            ref ws.EndTurnPrefixState,
            ref prefixCold,
            rules,
            ws.Scratch,
            default);

        if (!preRes.Executed)
            return;

        if (preRes.NeedsChoice)
        {
            ExpandActionWithChoices(
                ws,
                in parent,
                parentCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                HotAction.EndTurn(),
                potionCostDelta: 0,
                potionSlotBit: 0,
                optionalPaidCountDelta: 0,
                explicitPotionDelta: 0,
                ambergrisDelta: 0);
            return;
        }

        if (preRes.Outcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in ws.EndTurnPrefixState))
        {
            ws.WaveTransitions++;
            CombatHotState.CopyLiveFrom(in ws.EndTurnPrefixState, ref ws.WorkingState);
            StageCompletedTransition(
                ws,
                in parent,
                prefixCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                HotAction.EndTurn(),
                default,
                potionCostDelta: 0,
                potionSlotBit: 0,
                optionalPaidCountDelta: 0,
                explicitPotionDelta: 0,
                ambergrisDelta: 0);
            return;
        }

        CombatHotState.CopyLiveFrom(in ws.EndTurnPrefixState, ref ws.WorkingState);
        HotColdSidecar? turnCold = prefixCold;
        HotStepResult startRes = HotCombatEngine.StepStartPlayerTurn(
            ref ws.WorkingState,
            ref turnCold,
            rules,
            ws.Scratch,
            default);

        if (!startRes.Executed)
            return;

        if (!startRes.NeedsChoice)
        {
            ws.WaveTransitions++;
            StageCompletedTransition(
                ws,
                in parent,
                turnCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                HotAction.EndTurn(),
                default,
                potionCostDelta: 0,
                potionSlotBit: 0,
                optionalPaidCountDelta: 0,
                explicitPotionDelta: 0,
                ambergrisDelta: 0);
            return;
        }

        ws.WaveEndTurnPrefixCaptures++;
        ExpandChoiceTree(
            ws,
            in parent,
            in ws.EndTurnPrefixState,
            prefixCold,
            turnCold,
            rules,
            in policy,
            in evalLookup,
            in config,
            in frozenIncumbent,
            HotAction.EndTurn(),
            isEndTurnStartPrefix: true,
            potionCostDelta: 0,
            potionSlotBit: 0,
            optionalPaidCountDelta: 0,
            explicitPotionDelta: 0,
            ambergrisDelta: 0);
    }

    private static void ExpandActionWithChoices(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotColdSidecar? parentCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        byte ambergrisDelta,
        ReadOnlySpan<short> rootPotionCosts = default)
    {
        CombatHotState.CopyLiveFrom(in ws.ParentState, ref ws.WorkingState);
        HotColdSidecar? childCold = parentCold;

        long tStep = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotStepResult firstRes = HotCombatEngine.Step(
            ref ws.WorkingState,
            ref childCold,
            rules,
            ws.Scratch,
            action,
            default);
        if (ws.MeasurePhasePerformance)
            ws.WaveNonChoiceStepTicks += Stopwatch.GetTimestamp() - tStep;

        if (!firstRes.Executed)
            return;

        if (action.Kind == HotActionKind.UsePotion)
        {
            potionCostDelta = HotPotionPolicy.ComputePotionSpendHp(
                in ws.ParentState, in ws.WorkingState, action.SlotOrHandIdx, rules, rootPotionCosts, in policy);
            if (HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(
                    parent.PotionStrategicCost, potionCostDelta, optionalPaidCountDelta, config.MaxOptionalPotionStrategicCost))
            {
                return;
            }
        }

        if (!firstRes.NeedsChoice)
        {
            ws.WaveTransitions++;
            StageCompletedTransition(
                ws,
                in parent,
                childCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                action,
                default,
                potionCostDelta,
                potionSlotBit,
                optionalPaidCountDelta,
                explicitPotionDelta,
                ambergrisDelta);
            return;
        }

        ExpandChoiceTree(
            ws,
            in parent,
            in ws.ParentState,
            parentCold,
            childCold,
            rules,
            in policy,
            in evalLookup,
            in config,
            in frozenIncumbent,
            action,
            isEndTurnStartPrefix: false,
            potionCostDelta,
            potionSlotBit,
            optionalPaidCountDelta,
            explicitPotionDelta,
            ambergrisDelta);
    }

    private static void ExpandChoiceTree(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotColdSidecar? firstPausedCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        bool isEndTurnStartPrefix,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        byte ambergrisDelta)
    {
        if (!ws.MeasurePhasePerformance)
        {
            ExpandChoiceTreeInner(
                ws, in parent, in replayBaseState, replayBaseCold, firstPausedCold, rules, in policy,
                in evalLookup, in config, in frozenIncumbent, action, isEndTurnStartPrefix,
                potionCostDelta, potionSlotBit, optionalPaidCountDelta, explicitPotionDelta, ambergrisDelta);
            return;
        }
        long tCt = Stopwatch.GetTimestamp();
        try
        {
            ExpandChoiceTreeInner(
                ws, in parent, in replayBaseState, replayBaseCold, firstPausedCold, rules, in policy,
                in evalLookup, in config, in frozenIncumbent, action, isEndTurnStartPrefix,
                potionCostDelta, potionSlotBit, optionalPaidCountDelta, explicitPotionDelta, ambergrisDelta);
        }
        finally
        {
            ws.WaveChoiceTreeTicks += Stopwatch.GetTimestamp() - tCt;
        }
    }

    private static void ExpandChoiceTreeInner(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotColdSidecar? firstPausedCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        bool isEndTurnStartPrefix,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        byte ambergrisDelta)
    {
        int rawFirstCount = HotCombatEngine.EnumerateChoiceOptions(
            in ws.WorkingState,
            firstPausedCold,
            rules,
            ws.Scratch,
            ws.ChoiceOptBuf,
            policy.NeverPlayCardDefIds);
        if (rawFirstCount <= 0)
            return;
        if (rawFirstCount >= ws.ChoiceOptBuf.Length)
        {
            ws.WaveBranchTruncations++;
            RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: optionalPaidCountDelta > 0);
        }

        HotChoiceKind firstKind = ws.Scratch.PendingChoiceKind;
        ushort firstGroupSeq = ws.Scratch.PendingChoiceGroupSeq;
        HotChoiceGroupFlags firstGroupFlags = ws.Scratch.PendingChoiceGroupFlags;
        byte firstChoiceMin = ws.Scratch.PendingChoiceMin;
        byte firstChoiceMax = ws.Scratch.PendingChoiceMax;
        int maxBranches = ResolveChoiceBranchCap(firstKind, action.Kind, in config);
        int resolvedCap = action.Kind == HotActionKind.TurnSetup
            ? Math.Clamp(
                Math.Max(maxBranches, HotExpansionWorkspace.ChoiceResolvedCapacity),
                HotExpansionWorkspace.ChoiceResolvedCapacity,
                HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity)
            : HotExpansionWorkspace.ChoiceResolvedCapacity;
        int layerCap = action.Kind == HotActionKind.TurnSetup
            ? Math.Max(
                HotExpansionWorkspace.ChoiceLayerCapacity,
                Math.Min(HotExpansionWorkspace.TurnSetupChoiceLayerCapacity, resolvedCap + 128))
            : HotExpansionWorkspace.ChoiceLayerCapacity;

        bool hasNone = false;
        int optCount = 0;
        for (int i = 0; i < rawFirstCount; i++)
        {
            HotChoiceSelection opt = ws.ChoiceOptBuf[i];
            if (opt.Kind == HotChoiceKind.None)
            {
                hasNone = true;
                continue;
            }
            ws.ChoiceOptBuf[optCount++] = opt;
        }

        if (optCount == 0 && !hasNone)
            return;

        // Clear per-action local TT for completed post-choice states.
        ws.LocalChoiceTtUsed.AsSpan().Clear();
        ws.ChoiceArena.Reset(retainBlocks: true);
        int resolvedCount = 0;

        int nextExplicit = parent.ExplicitPotionCount + explicitPotionDelta;
        int nextOptionalPaid = parent.OptionalPaidPotionCount + optionalPaidCountDelta;
        int nextPotionCost = parent.PotionStrategicCost + potionCostDelta;
        ushort nextPotionMask = (ushort)(parent.PotionMask | potionSlotBit);

        // Domain-agnostic 2-round coordinate-ascent marginal pre-screening when a multi-pick / optional-subset
        // prompt has combinatorial fanout exceeding the exact exhaustive resolved capacity (zero card-ID hardcoding).
        Span<ushort> screenedUids = stackalloc ushort[16];
        Span<ushort> screenedDefIds = stackalloc ushort[16];
        int screenedCount = 0;
        bool hasScreenedFilter = false;

        bool isMultiPick = (firstGroupFlags & HotChoiceGroupFlags.MultiPick) != 0;
        bool isOptional = (firstGroupFlags & HotChoiceGroupFlags.Optional) != 0;
        bool isUnordered = (firstGroupFlags & HotChoiceGroupFlags.Unordered) != 0;
        bool isStartTurnChoice = parent.Turn == policy.StartTurnNumber;
        bool shouldScreenOptional = isOptional
            && ((!isUnordered && (optCount >= 6 || (optCount == 5 && resolvedCap < 326)))
                || (optCount > 6
                    && (optCount >= 16
                        || (1 << optCount) > resolvedCap
                        || (!isStartTurnChoice && action.Kind != HotActionKind.TurnSetup && config.ChoiceScreeningTier != 0 && optCount >= 7))));
        bool shouldScreenFixedK = false;
        if (isMultiPick && !isOptional && optCount > 4)
        {
            int hintK = firstChoiceMax > 0 ? firstChoiceMax : firstChoiceMin;
            if (hintK > 1)
                shouldScreenFixedK = CountChoiceCombinations(optCount, hintK, isUnordered, resolvedCap + 1) > resolvedCap;
            else
                shouldScreenFixedK = (!isUnordered && optCount >= 6) || (isUnordered && optCount >= 9);
        }

        if (isMultiPick && (shouldScreenOptional || shouldScreenFixedK))
        {
            hasScreenedFilter = ScreenHighBranchingMultiPick(
                ws,
                in parent,
                in replayBaseState,
                replayBaseCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                action,
                isEndTurnStartPrefix,
                firstGroupSeq,
                firstGroupFlags,
                resolvedCap,
                nextExplicit,
                nextOptionalPaid,
                nextPotionCost,
                nextPotionMask,
                ref optCount,
                screenedUids,
                screenedDefIds,
                out screenedCount,
                ref resolvedCount);
            if (hasScreenedFilter)
            {
                ws.WaveBranchTruncations++;
                RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: optionalPaidCountDelta > 0);
            }
        }

        // Canonical UID sort at depth 0 for unordered groups ensures clean deterministic expansion.
        if (isUnordered && optCount > 1)
            SortChoiceOptionsByUid(ws.ChoiceOptBuf.AsSpan(0, optCount));

        HotChoicePrefix[] currLayer = ws.ChoiceLayerA;
        HotChoicePrefix[] nextLayer = ws.ChoiceLayerB;
        int currCount = 0;

        if (hasNone && currCount < layerCap)
        {
            HotChoicePrefix nonePfx = default;
            nonePfx.Selections[0] = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
            nonePfx.Count = 1;
            nonePfx.LastGroupSeq = firstGroupSeq;
            nonePfx.LastGroupFlags = firstGroupFlags;
            currLayer[currCount++] = nonePfx;
        }

        int depth0Limit = Math.Min(optCount, layerCap - currCount);
        if (depth0Limit < optCount)
        {
            ws.WaveBranchTruncations++;
            RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: optionalPaidCountDelta > 0);
        }
        for (int i = 0; i < depth0Limit; i++)
        {
            HotChoiceSelection opt = ws.ChoiceOptBuf[i];
            HotChoicePrefix pfx = default;
            pfx.Selections[0] = opt;
            pfx.Count = 1;
            pfx.LastGroupSeq = firstGroupSeq;
            pfx.LastGroupFlags = firstGroupFlags;
            pfx.LastChoiceUid = opt.CardUidOrIndex;
            currLayer[currCount++] = pfx;
        }

        // Layer-by-layer BFS over choice sequences (eliminates DFS c_0 fixation and supports
        // exact 1-to-1 multiset bijection via strictly increasing min-class UIDs).
        bool choiceTreeTruncated = false;
        while (currCount > 0 && resolvedCount < resolvedCap)
        {
            int nextCount = 0;

            for (int idx = 0; idx < currCount; idx++)
            {
                if (resolvedCount >= resolvedCap)
                {
                    choiceTreeTruncated = true;
                    break;
                }

                HotChoicePrefix pfx = currLayer[idx];

                CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
                HotColdSidecar? branchCold = replayBaseCold;
                if (isEndTurnStartPrefix)
                    ws.WaveEndTurnPrefixReuses++;
                ws.WaveChoiceBranches++;

                HotStepResult res;
                try
                {
                    res = isEndTurnStartPrefix
                        ? HotCombatEngine.StepStartPlayerTurn(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, pfx.AsSpan())
                        : HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, pfx.AsSpan());
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                    continue;
                }

                if (!res.Executed)
                    continue;

                if (!res.NeedsChoice)
                {
                    ws.WaveTransitions++;
                    TryRecordResolvedChoice(
                        ws,
                        in parent,
                        branchCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent,
                        action.Kind,
                        in pfx,
                        resolvedCap,
                        nextExplicit,
                        nextOptionalPaid,
                        nextPotionCost,
                        nextPotionMask,
                        ref resolvedCount);
                }
                else if (pfx.Count < HotLimits.MaxChoicesPerAction)
                {
                    if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                        && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
                    {
                        continue;
                    }

                    int subOptCount;
                    try
                    {
                        subOptCount = HotCombatEngine.EnumerateChoiceOptions(
                            in ws.WorkingState,
                            branchCold,
                            rules,
                            ws.Scratch,
                            ws.ChoiceSubOptBuf,
                            policy.NeverPlayCardDefIds);
                    }
                    catch (HotCapacityExceededException)
                    {
                        ws.WaveCapacityExceededDrops++;
                        continue;
                    }

                    if (subOptCount <= 0)
                        continue;
                    if (subOptCount >= ws.ChoiceSubOptBuf.Length)
                        choiceTreeTruncated = true;

                    ushort subGroupSeq = ws.Scratch.PendingChoiceGroupSeq;
                    HotChoiceGroupFlags subGroupFlags = ws.Scratch.PendingChoiceGroupFlags;
                    bool sameGroup = subGroupSeq != 0 && subGroupSeq == pfx.LastGroupSeq;
                    bool enforceCanonicalUid = sameGroup
                        && (subGroupFlags & HotChoiceGroupFlags.Unordered) != 0
                        && IsPileChoiceKind(ws.Scratch.PendingChoiceKind);
                    bool applyScreenedFilter = hasScreenedFilter && subGroupSeq == firstGroupSeq;

                    for (int sIdx = 0; sIdx < subOptCount; sIdx++)
                    {
                        HotChoiceSelection opt = ws.ChoiceSubOptBuf[sIdx];
                        if (opt.Kind == HotChoiceKind.None)
                        {
                            if (nextCount >= layerCap)
                            {
                                choiceTreeTruncated = true;
                                break;
                            }
                            HotChoicePrefix stopPfx = pfx;
                            stopPfx.Selections[stopPfx.Count] = opt;
                            stopPfx.Count++;
                            stopPfx.LastGroupSeq = subGroupSeq;
                            stopPfx.LastGroupFlags = subGroupFlags;
                            nextLayer[nextCount++] = stopPfx;
                            continue;
                        }

                        if (enforceCanonicalUid && opt.CardUidOrIndex <= pfx.LastChoiceUid)
                            continue;

                        if (applyScreenedFilter
                            && !ContainsUShort(screenedUids[..screenedCount], opt.CardUidOrIndex)
                            && !ContainsUShort(screenedDefIds[..screenedCount], opt.CardDefId))
                        {
                            continue;
                        }

                        if (nextCount >= layerCap)
                        {
                            choiceTreeTruncated = true;
                            break;
                        }

                        HotChoicePrefix nextPfx = pfx;
                        nextPfx.Selections[nextPfx.Count] = opt;
                        nextPfx.Count++;
                        nextPfx.LastGroupSeq = subGroupSeq;
                        nextPfx.LastGroupFlags = subGroupFlags;
                        nextPfx.LastChoiceUid = opt.CardUidOrIndex;
                        nextLayer[nextCount++] = nextPfx;
                    }
                }
                else
                {
                    ws.WaveCapacityExceededDrops++;
                }
            }

            (currLayer, nextLayer) = (nextLayer, currLayer);
            currCount = nextCount;
        }

        if (choiceTreeTruncated || (currCount > 0 && resolvedCount >= resolvedCap))
        {
            ws.WaveBranchTruncations++;
            RecordDroppedParentBound(ws, in parent, in policy, in config, paidActionOnly: optionalPaidCountDelta > 0);
        }

        if (action.Kind == HotActionKind.TurnSetup
            && (choiceTreeTruncated || hasScreenedFilter || (currCount > 0 && resolvedCount >= resolvedCap))
            && HasUnsatisfiedHardPotionConstraint(parent.PotionMask, parent.ExplicitPotionCount, in policy))
        {
            TryProbeTurnSetupPlayContinuation(
                ws,
                in parent,
                in replayBaseState,
                replayBaseCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                in frozenIncumbent,
                action,
                resolvedCap,
                nextExplicit,
                nextOptionalPaid,
                nextPotionCost,
                nextPotionMask,
                ref resolvedCount);
        }

        if (resolvedCount <= 0)
            return;

        try
        {
            CommitResolvedChoices(
                ws,
                in parent,
                rules,
                in policy,
                in evalLookup,
                in config,
                action,
                firstKind,
                isOptionalChoice: isOptional,
                isEndTurnStartPrefix,
                resolvedCount,
                maxBranches,
                potionCostDelta,
                potionSlotBit,
                optionalPaidCountDelta,
                explicitPotionDelta,
                ambergrisDelta);
        }
        finally
        {
            for (int i = 0; i < resolvedCount; i++)
                ws.ChoiceResolved[i].Cold = null;
        }
    }

    private static bool ScreenHighBranchingMultiPick(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        bool isEndTurnStartPrefix,
        ushort firstGroupSeq,
        HotChoiceGroupFlags firstGroupFlags,
        int resolvedCap,
        int nextExplicit,
        int nextOptionalPaid,
        int nextPotionCost,
        ushort nextPotionMask,
        ref int optCount,
        Span<ushort> screenedUids,
        Span<ushort> screenedDefIds,
        out int screenedCount,
        ref int resolvedCount)
    {
        screenedCount = 0;
        int n = optCount;
        bool isOptional = (firstGroupFlags & HotChoiceGroupFlags.Optional) != 0;
        bool isUnordered = (firstGroupFlags & HotChoiceGroupFlags.Unordered) != 0;

        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            nextPotionCost,
            nextOptionalPaid,
            in policy);

        if (isOptional)
        {
            // Optional multi-pick (0..N, e.g. GamblingChip / Purity+ / Guards / Ashwater on 7..10 distinct cards):
            // 1) Measure O(N) single-item marginal value of [opt[i], None] via 1-turn lookahead rollout.
            for (int i = 0; i < n; i++)
            {
                ws.MarginalOrderBuf[i] = i;
                ws.MarginalScoreBuf[i] = ProbeOptionalSingleItem(
                    ws,
                    in replayBaseState,
                    replayBaseCold,
                    rules,
                    in policy,
                    in evalLookup,
                    in config,
                    action,
                    isEndTurnStartPrefix,
                    ws.ChoiceOptBuf[i],
                    netPotionCostCenti,
                    parent.ActionCount + 1);
            }

            SortMarginalIndicesDescending(ws.MarginalOrderBuf.AsSpan(0, n), ws.MarginalScoreBuf, ws.ChoiceOptBuf);

            // 2) Directly evaluate greedy cumulative subsets above the exhaustive top-k core
            //    so keeping 1..3 cards and mulliganing 7..9 bricks on a 10-card hand is always explored!
            bool isStartTurnScreen = parent.Turn == policy.StartTurnNumber;
            int exhaustiveKeep = !isUnordered
                ? (resolvedCap >= 326 ? 5 : 4)
                : (resolvedCap >= 256
                    ? 7
                    : (!isStartTurnScreen && action.Kind != HotActionKind.TurnSetup && config.ChoiceScreeningTier != 0 ? 5 : 6));
            int maxGreedy = Math.Min(n, HotLimits.MaxChoicesPerAction - 1);
            for (int subsetSize = exhaustiveKeep + 1; subsetSize <= maxGreedy && resolvedCount < resolvedCap; subsetSize++)
            {
                HotChoicePrefix greedyPfx = default;
                for (int j = 0; j < subsetSize; j++)
                    greedyPfx.Selections[j] = ws.ChoiceOptBuf[ws.MarginalOrderBuf[j]];
                greedyPfx.Count = (byte)subsetSize;
                if (isUnordered)
                    SortPrefixSelectionsByUid(ref greedyPfx);

                CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
                HotColdSidecar? branchCold = replayBaseCold;
                if (isEndTurnStartPrefix)
                    ws.WaveEndTurnPrefixReuses++;
                ws.WaveChoiceBranches++;

                HotStepResult res;
                try
                {
                    res = isEndTurnStartPrefix
                        ? HotCombatEngine.StepStartPlayerTurn(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, greedyPfx.AsSpan())
                        : HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, greedyPfx.AsSpan());

                    if (res.Executed && res.NeedsChoice && ws.Scratch.PendingChoiceMin == 0 && greedyPfx.Count < HotLimits.MaxChoicesPerAction)
                    {
                        greedyPfx.Selections[greedyPfx.Count++] = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
                        CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
                        branchCold = replayBaseCold;
                        ws.WaveChoiceBranches++;
                        res = isEndTurnStartPrefix
                            ? HotCombatEngine.StepStartPlayerTurn(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, greedyPfx.AsSpan())
                            : HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, greedyPfx.AsSpan());
                    }
                }
                catch (HotCapacityExceededException)
                {
                    ws.WaveCapacityExceededDrops++;
                    continue;
                }

                if (res.Executed && !res.NeedsChoice)
                {
                    greedyPfx.Count = checked((byte)ws.Scratch.ChoiceCursor);
                    ws.WaveTransitions++;
                    TryRecordResolvedChoice(
                        ws,
                        in parent,
                        branchCold,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        in frozenIncumbent,
                        action.Kind,
                        in greedyPfx,
                        resolvedCap,
                        nextExplicit,
                        nextOptionalPaid,
                        nextPotionCost,
                        nextPotionMask,
                        ref resolvedCount);
                }
            }

            // 3) Exhaustively explore all 2^exhaustiveKeep subsets over the Top marginal items.
            int keep = Math.Min(exhaustiveKeep, Math.Min(n, screenedUids.Length));
            CompactScreenedOptions(ws, keep, screenedUids, screenedDefIds, out screenedCount, out optCount);
            return true;
        }

        // Fixed-k multi-pick: step option 0 WITHOUT running a rollout first to observe exact k and skip
        // screening cleanly whenever k <= 1 or C(n, k) <= resolvedCap (eliminates 100% of wasted discovery probes).
        Span<ushort> tailAnchors = stackalloc ushort[4];
        int tailAnchorCount = 0;
        for (int a = n - 1; a >= 0 && tailAnchorCount < 4; a--)
            tailAnchors[tailAnchorCount++] = ws.ChoiceOptBuf[a].CardUidOrIndex;

        // Combined mid+head anchor list eliminates toxic-edge bias for k=2..4 while keeping Round 1 to 2 anchors.
        Span<ushort> headMidAnchors = stackalloc ushort[4];
        int headMidAnchorCount = 0;
        if (n > 2) headMidAnchors[headMidAnchorCount++] = ws.ChoiceOptBuf[n / 2].CardUidOrIndex;
        headMidAnchors[headMidAnchorCount++] = ws.ChoiceOptBuf[0].CardUidOrIndex;
        if (n > 3) headMidAnchors[headMidAnchorCount++] = ws.ChoiceOptBuf[(n / 2) + 1].CardUidOrIndex;
        if (n > 1) headMidAnchors[headMidAnchorCount++] = ws.ChoiceOptBuf[1].CardUidOrIndex;

        bool step0Ok = StepFixedKItemToCompletion(
            ws,
            in replayBaseState,
            replayBaseCold,
            rules,
            in policy,
            action,
            isEndTurnStartPrefix,
            firstGroupSeq,
            ws.ChoiceOptBuf[0],
            tailAnchors[..tailAnchorCount],
            out HotColdSidecar? step0Cold,
            out int observedK);

        if (observedK <= 1 || CountChoiceCombinations(n, observedK, isUnordered, resolvedCap + 1) <= resolvedCap)
            return false;

        // Round 1: Evaluate every option i across tail (+ head/mid in Stage 4 or smaller n <= 10).
        bool useSecondAnchor = config.ChoiceScreeningTier == 0 || n <= 10;
        ws.MarginalOrderBuf[0] = 0;
        long probe0Tail = step0Ok
            ? ScoreCompletedFixedKProbe(
                ws, step0Cold, rules, in policy, in evalLookup, in config,
                isEndTurnStartPrefix, netPotionCostCenti, parent.ActionCount + 1)
            : long.MinValue / 4;
        if (useSecondAnchor)
        {
            long probe0HeadMid = ProbeFixedKItem(
                ws,
                in replayBaseState,
                replayBaseCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                action,
                isEndTurnStartPrefix,
                firstGroupSeq,
                ws.ChoiceOptBuf[0],
                headMidAnchors[..headMidAnchorCount],
                netPotionCostCenti,
                parent.ActionCount + 1,
                out _);
            ws.MarginalScoreBuf[0] = Math.Max(probe0Tail, probe0HeadMid);
        }
        else
        {
            ws.MarginalScoreBuf[0] = probe0Tail;
        }

        for (int i = 1; i < n; i++)
        {
            ws.MarginalOrderBuf[i] = i;
            long sTail = ProbeFixedKItem(
                ws,
                in replayBaseState,
                replayBaseCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                action,
                isEndTurnStartPrefix,
                firstGroupSeq,
                ws.ChoiceOptBuf[i],
                tailAnchors[..tailAnchorCount],
                netPotionCostCenti,
                parent.ActionCount + 1,
                out int kSeen);
            if (kSeen > observedK)
                observedK = kSeen;

            if (useSecondAnchor)
            {
                long sHeadMid = ProbeFixedKItem(
                    ws,
                    in replayBaseState,
                    replayBaseCold,
                    rules,
                    in policy,
                    in evalLookup,
                    in config,
                    action,
                    isEndTurnStartPrefix,
                    firstGroupSeq,
                    ws.ChoiceOptBuf[i],
                    headMidAnchors[..headMidAnchorCount],
                    netPotionCostCenti,
                    parent.ActionCount + 1,
                    out _);
                ws.MarginalScoreBuf[i] = Math.Max(sTail, sHeadMid);
            }
            else
            {
                ws.MarginalScoreBuf[i] = sTail;
            }
        }

        // Round 2 (Coordinate Ascent): Pair every option i directly alongside the Round-1 MVP winners
        // so 2-card and 3-card combos (e.g. Bludgeon+ + Slice + Anger on Dredge) surface immediately!
        SortMarginalIndicesDescending(ws.MarginalOrderBuf.AsSpan(0, n), ws.MarginalScoreBuf, ws.ChoiceOptBuf);
        Span<ushort> mvpAnchors = stackalloc ushort[4];
        int mvpAnchorCount = 0;
        for (int a = 0; a < Math.Min(3, n); a++)
            mvpAnchors[mvpAnchorCount++] = ws.ChoiceOptBuf[ws.MarginalOrderBuf[a]].CardUidOrIndex;
        mvpAnchors[mvpAnchorCount++] = ws.ChoiceOptBuf[n - 1].CardUidOrIndex;

        for (int i = 0; i < n; i++)
        {
            ws.MarginalOrderBuf[i] = i;
            long sMvp = ProbeFixedKItem(
                ws,
                in replayBaseState,
                replayBaseCold,
                rules,
                in policy,
                in evalLookup,
                in config,
                action,
                isEndTurnStartPrefix,
                firstGroupSeq,
                ws.ChoiceOptBuf[i],
                mvpAnchors[..mvpAnchorCount],
                netPotionCostCenti,
                parent.ActionCount + 1,
                out _);
            if (sMvp > ws.MarginalScoreBuf[i])
                ws.MarginalScoreBuf[i] = sMvp;
        }

        SortMarginalIndicesDescending(ws.MarginalOrderBuf.AsSpan(0, n), ws.MarginalScoreBuf, ws.ChoiceOptBuf);
        int targetS = config.ChoiceScreeningTier is 1 or 2
            ? (observedK <= 2 ? 10 : observedK == 3 ? 8 : 7)
            : (observedK <= 2 ? 12 : observedK == 3 ? 10 : 8);
        while (targetS > observedK && CountChoiceCombinations(targetS, observedK, isUnordered, resolvedCap + 1) > resolvedCap)
            targetS--;
        int keepFixed = Math.Min(targetS, Math.Min(n, screenedUids.Length));
        CompactScreenedOptions(ws, keepFixed, screenedUids, screenedDefIds, out screenedCount, out optCount);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountChoiceCombinations(int n, int k, bool unordered, int cap)
    {
        if (k <= 0)
            return 1;
        if (k > n)
            return 0;
        if (!unordered)
        {
            long perm = 1;
            for (int i = 0; i < k; i++)
            {
                perm *= (n - i);
                if (perm >= cap)
                    return cap;
            }
            return (int)perm;
        }

        int kk = Math.Min(k, n - k);
        long comb = 1;
        for (int i = 1; i <= kk; i++)
        {
            comb = (comb * (n - kk + i)) / i;
            if (comb >= cap)
                return cap;
        }
        return (int)comb;
    }

    private static void CompactScreenedOptions(
        HotExpansionWorkspace ws,
        int keep,
        Span<ushort> screenedUids,
        Span<ushort> screenedDefIds,
        out int screenedCount,
        out int optCount)
    {
        Span<HotChoiceSelection> kept = stackalloc HotChoiceSelection[16];
        for (int i = 0; i < keep; i++)
        {
            HotChoiceSelection sel = ws.ChoiceOptBuf[ws.MarginalOrderBuf[i]];
            kept[i] = sel;
            screenedUids[i] = sel.CardUidOrIndex;
            screenedDefIds[i] = sel.CardDefId;
        }
        for (int i = 0; i < keep; i++)
            ws.ChoiceOptBuf[i] = kept[i];
        screenedCount = keep;
        optCount = keep;
    }

    private static long ScoreChoiceState(
        HotExpansionWorkspace ws, HotColdSidecar? cold, HotRules rules, in HotSearchPolicy policy,
        in HotEvalLookup lookup, in HotWaveExpansionConfig config, int potionCost, int actionCount)
    {
        HotFastSummary summary = HotEvaluator.ExtractStage1(in ws.WorkingState, in policy);
        HotEvaluator.EvaluateState(in ws.WorkingState, cold, rules, in policy, in lookup,
            in summary, potionCost, actionCount, config.EvalMode, out HotEvalFeatures eval,
            relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
        return eval.Score;
    }

    private static long ProbeOptionalSingleItem(
        HotExpansionWorkspace ws,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        HotAction action,
        bool isEndTurnStartPrefix,
        HotChoiceSelection item,
        int netPotionCostCenti,
        int childActionCount)
    {
        HotChoicePrefix pfx = default;
        pfx.Selections[0] = item;
        pfx.Count = 1;

        for (int step = 0; step < 4; step++)
        {
            CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
            HotColdSidecar? branchCold = replayBaseCold;
            HotStepResult res;
            try
            {
                res = isEndTurnStartPrefix
                    ? HotCombatEngine.StepStartPlayerTurn(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, pfx.AsSpan())
                    : HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, pfx.AsSpan());
            }
            catch (HotCapacityExceededException)
            {
                return long.MinValue / 4;
            }

            if (!res.Executed)
                return long.MinValue / 4;

            if (!res.NeedsChoice)
            {
                if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                    && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
                {
                    return long.MinValue / 4;
                }

                if (!config.EnableChoiceLookahead)
                    return ScoreChoiceState(ws, branchCold, rules, in policy, in evalLookup, in config,
                        netPotionCostCenti, childActionCount);
                int probeMaxTurnsAhead = (isEndTurnStartPrefix || ws.WorkingState.Energy == 0) ? 1 : 0;
                long tCp = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
                HotMiniRolloutResult probe = EvaluateChoiceProbeFromWorkingState(
                    ws,
                    ref ws.WorkingState,
                    ref branchCold,
                    rules,
                    in policy,
                    in evalLookup,
                    config.EvalMode,
                    maxTurnsAhead: probeMaxTurnsAhead,
                    netPotionCostCenti: netPotionCostCenti,
                    actionCount: childActionCount,
                    relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
                if (ws.MeasurePhasePerformance)
                    ws.WaveChoiceProbeTicks += Stopwatch.GetTimestamp() - tCp;
                return EncodeProbeRankScore(in probe, in policy);
            }

            if (pfx.Count >= HotLimits.MaxChoicesPerAction)
                return long.MinValue / 4;

            if (ws.Scratch.PendingChoiceMin == 0)
            {
                pfx.Selections[pfx.Count++] = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
            }
            else
            {
                int subCount = HotCombatEngine.EnumerateChoiceOptions(
                    in ws.WorkingState, branchCold, rules, ws.Scratch, ws.ChoiceSubOptBuf,
                    policy.NeverPlayCardDefIds);
                if (subCount <= 0)
                    return long.MinValue / 4;
                pfx.Selections[pfx.Count++] = ws.ChoiceSubOptBuf[subCount - 1];
            }
        }

        return long.MinValue / 4;
    }

    private static bool StepFixedKItemToCompletion(
        HotExpansionWorkspace ws,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotRules rules,
        in HotSearchPolicy policy,
        HotAction action,
        bool isEndTurnStartPrefix,
        ushort firstGroupSeq,
        HotChoiceSelection item,
        ReadOnlySpan<ushort> anchorUids,
        out HotColdSidecar? finalCold,
        out int observedGroupPicks)
    {
        observedGroupPicks = 1;
        finalCold = replayBaseCold;
        HotChoicePrefix pfx = default;
        pfx.Selections[0] = item;
        pfx.Count = 1;

        for (int step = 0; step < HotLimits.MaxChoicesPerAction; step++)
        {
            CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
            HotColdSidecar? branchCold = replayBaseCold;
            HotStepResult res;
            try
            {
                res = isEndTurnStartPrefix
                    ? HotCombatEngine.StepStartPlayerTurn(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, pfx.AsSpan())
                    : HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, pfx.AsSpan());
            }
            catch (HotCapacityExceededException)
            {
                return false;
            }

            if (!res.Executed)
                return false;

            if (!res.NeedsChoice)
            {
                if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
                    && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
                {
                    return false;
                }
                finalCold = branchCold;
                return true;
            }

            if (pfx.Count >= HotLimits.MaxChoicesPerAction)
                return false;

            if (ws.Scratch.PendingChoiceGroupSeq == firstGroupSeq)
                observedGroupPicks++;

            int subCount = HotCombatEngine.EnumerateChoiceOptions(
                in ws.WorkingState, branchCold, rules, ws.Scratch, ws.ChoiceSubOptBuf,
                policy.NeverPlayCardDefIds);
            if (subCount <= 0)
                return false;

            HotChoiceSelection nextSel = default;
            bool picked = false;
            if (ws.Scratch.PendingChoiceGroupSeq == firstGroupSeq)
            {
                for (int a = 0; a < anchorUids.Length && !picked; a++)
                {
                    ushort targetUid = anchorUids[a];
                    for (int j = 0; j < subCount; j++)
                    {
                        HotChoiceSelection cand = ws.ChoiceSubOptBuf[j];
                        if (cand.Kind != HotChoiceKind.None && cand.CardUidOrIndex == targetUid)
                        {
                            nextSel = cand;
                            picked = true;
                            break;
                        }
                    }
                }
            }

            if (!picked)
            {
                // Fallback deterministically to last non-None option (or None if only None exists).
                nextSel = ws.ChoiceSubOptBuf[subCount - 1];
                for (int j = subCount - 1; j >= 0; j--)
                {
                    if (ws.ChoiceSubOptBuf[j].Kind != HotChoiceKind.None)
                    {
                        nextSel = ws.ChoiceSubOptBuf[j];
                        break;
                    }
                }
            }

            pfx.Selections[pfx.Count++] = nextSel;
        }

        return false;
    }

    private static long ScoreCompletedFixedKProbe(
        HotExpansionWorkspace ws,
        HotColdSidecar? branchCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        bool isEndTurnStartPrefix,
        int netPotionCostCenti,
        int childActionCount)
    {
        if (!config.EnableChoiceLookahead)
            return ScoreChoiceState(ws, branchCold, rules, in policy, in evalLookup, in config,
                netPotionCostCenti, childActionCount);
        int probeMaxTurnsAhead = (isEndTurnStartPrefix || ws.WorkingState.Energy == 0) ? 1 : 0;
        long tCp = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotMiniRolloutResult probe = EvaluateChoiceProbeFromWorkingState(
            ws,
            ref ws.WorkingState,
            ref branchCold,
            rules,
            in policy,
            in evalLookup,
            config.EvalMode,
            maxTurnsAhead: probeMaxTurnsAhead,
            netPotionCostCenti: netPotionCostCenti,
            actionCount: childActionCount,
            relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
        if (ws.MeasurePhasePerformance)
            ws.WaveChoiceProbeTicks += Stopwatch.GetTimestamp() - tCp;
        return EncodeProbeRankScore(in probe, in policy);
    }

    private static long ProbeFixedKItem(
        HotExpansionWorkspace ws,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        HotAction action,
        bool isEndTurnStartPrefix,
        ushort firstGroupSeq,
        HotChoiceSelection item,
        ReadOnlySpan<ushort> anchorUids,
        int netPotionCostCenti,
        int childActionCount,
        out int observedGroupPicks)
    {
        if (!StepFixedKItemToCompletion(
                ws, in replayBaseState, replayBaseCold, rules, in policy, action,
                isEndTurnStartPrefix, firstGroupSeq, item, anchorUids,
                out HotColdSidecar? finalCold, out observedGroupPicks))
        {
            return long.MinValue / 4;
        }

        return ScoreCompletedFixedKProbe(
            ws, finalCold, rules, in policy, in evalLookup, in config,
            isEndTurnStartPrefix, netPotionCostCenti, childActionCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanLazyInheritSubtreeHazards(
        HotSubtreeHazardFlags parentHazards,
        in CombatHotState parentState,
        in CombatHotState childState,
        HotActionKind actionKind,
        bool isTurnOrSetupBoundary,
        bool hasChoices,
        bool hasActiveCertifiedIncumbent)
    {
        if ((parentHazards & HotSubtreeHazardFlags.Scanned) == 0)
            return false;

        // Potions can introduce RegenPower, combat-generated potions, or dirty generated cards.
        if (actionKind == HotActionKind.UsePotion
            || childState.CombatGeneratedPotionMask != parentState.CombatGeneratedPotionMask)
        {
            return false;
        }

        // Clean-parent monotone inheritance: once proven 0-hazard (only Scanned set), non-potion descendants stay 0-hazard.
        if (parentHazards == HotSubtreeHazardFlags.Scanned)
            return true;

        // Dirty parent: always rescan at turn boundaries (EndTurn) and TurnSetup completion boundaries.
        if (isTurnOrSetupBoundary)
            return false;

        // Mid-turn dirty micro-steps: without an active certified incumbent, L3 mid-turn pruning cannot fire;
        // defer rescan until turn boundary (sound conservative superset inheritance).
        if (!hasActiveCertifiedIncumbent)
            return true;

        // With an active certified incumbent, only rescan when this step could plausibly clear a hazard
        // (resolved a choice, changed Exhaust count, played/removed a card decreasing total count e.g. Power,
        // removed a Power e.g. ShowOffPower, or cleared ModifyHealAmount hook).
        bool mayClearHazard = hasChoices
            || childState.ExhaustCount != parentState.ExhaustCount
            || childState.TotalCardCount < parentState.TotalCardCount
            || childState.PowerCount < parentState.PowerCount
            || ((parentHazards & HotSubtreeHazardFlags.ModifyHealHook) != 0
                && (childState.ActiveHookMask & (ulong)HotHookMask.ModifyHealAmount) == 0);
        return !mayClearHazard;
    }

    private static void TryRecordResolvedChoice(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotColdSidecar? branchCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotActionKind actionKind,
        in HotChoicePrefix pfx,
        int resolvedCap,
        int nextExplicit,
        int nextOptionalPaid,
        int nextPotionCost,
        ushort nextPotionMask,
        ref int resolvedCount)
    {
        if (resolvedCount >= resolvedCap)
            return;

        if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
            && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
        {
            return;
        }

        HotSubtreeHazardFlags parentHazards = (HotSubtreeHazardFlags)parent.SubtreeHazardFlags;
        bool allowLazyInherit = false;
        if (policy.CanSubtreeBecomeBounded)
        {
            bool isTurnOrSetupBoundary = actionKind == HotActionKind.EndTurn
                || ws.WorkingState.PlayerTurnNumber != ws.ParentState.PlayerTurnNumber
                || ((ws.ParentState.CombatFlags & HotCombatFlags.PendingTurnSetup) != 0
                    && (ws.WorkingState.CombatFlags & HotCombatFlags.PendingTurnSetup) == 0);
            bool hasActiveIncumbent = !config.DisableCertifiedIncumbentPruning
                && (frozenIncumbent.HasCertifiedZeroPotionBound || frozenIncumbent.HasCertifiedOverallBound);
            allowLazyInherit = CanLazyInheritSubtreeHazards(
                parentHazards,
                in ws.ParentState,
                in ws.WorkingState,
                actionKind,
                isTurnOrSetupBoundary,
                hasChoices: true,
                hasActiveIncumbent);
        }
        HotFastSummary summary = HotEvaluator.ExtractStage1(
            in ws.WorkingState, in policy, branchCold, rules, parentHazards, allowLazyInherit);
        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            nextPotionCost,
            nextOptionalPaid,
            in policy);

        if (!config.DisableCertifiedIncumbentPruning
            && HotEvaluator.IsPrunedByCertifiedIncumbent(
                in summary,
                nextOptionalPaid,
                nextExplicit,
                netPotionCostCenti,
                in frozenIncumbent,
                in policy,
                nextPotionMask,
                config.AllowPaidOptionalPotionsInContinuation))
        {
            ws.WaveIncumbentPrunes++;
            return;
        }

        bool prePacked = false;
        int prePackedLen = 0;
        HotHash128 prePackedHash = default;
        if (!config.DisableCertifiedIncumbentPruning
            && ws.ForcedBoundCacheView != null
            && !policy.HasForcedDirectives
            && summary.Outcome == HotCombatOutcome.Ongoing
            && !summary.IsDefeat
            && !summary.IsEventDefeat)
        {
            byte explicitDelta = (byte)Math.Clamp(nextExplicit - parent.ExplicitPotionCount, 0, byte.MaxValue);
            byte autoDelta = DetectAutoPotionDelta(in ws.ParentState, in ws.WorkingState, explicitDelta);
            int nextTotalPotions = parent.PotionCount + explicitDelta + autoDelta;
            if (TryCheckForcedEndTurnIncumbentPrune(
                    ws,
                    ref ws.WorkingState,
                    ref branchCold,
                    rules,
                    in policy,
                    in config,
                    in frozenIncumbent,
                    nextPotionMask,
                    nextOptionalPaid,
                    nextExplicit,
                    nextTotalPotions,
                    netPotionCostCenti,
                    out prePacked,
                    out prePackedLen,
                    out prePackedHash))
            {
                ws.WaveIncumbentPrunes++;
                ws.WaveForcedEndTurnPrunes++;
                return;
            }
        }

        long tPh = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotStateHandle stagedHandle;
        ulong structHash;
        HotHash128 hash;
        if (prePacked)
        {
            ReadOnlySpan<byte> preSpan = ws.ForcedEndTurnPackBuf!.AsSpan(0, prePackedLen);
            hash = prePackedHash;
            if (!TryProbeLocalChoiceTt(ws, hash, preSpan, branchCold, out int ttSlot))
            {
                if (ws.MeasurePhasePerformance)
                    ws.WavePackHashTicks += Stopwatch.GetTimestamp() - tPh;
                return;
            }
            structHash = config.EnableStructuralDedup ? HotHash.ComputeStructuralHash(preSpan, branchCold) : 0UL;
            Span<byte> buf = ws.ChoiceArena.Reserve(prePackedLen);
            preSpan.CopyTo(buf);
            stagedHandle = ws.ChoiceArena.CommitReserved(prePackedLen);
            if (ttSlot >= 0)
                RecordLocalChoiceTt(ws, ttSlot, hash, stagedHandle, branchCold);
        }
        else
        {
            int packedSize = HotStatePacker.ComputePackedSize(in ws.WorkingState);
            Span<byte> buf = ws.ChoiceArena.Reserve(packedSize);
            int written = HotStatePacker.Pack(ref ws.WorkingState, ref branchCold, buf, canonicalize: true);
            ReadOnlySpan<byte> packedSpan = buf[..written];
            hash = HotHash.ComputeHash(packedSpan, branchCold);

            // Local per-action TT deduplicates equivalent completed post-choice states (e.g. {A,B} == {B,A})
            // with exact HotHash.PackedEquals verification so multi-choice actions remain 100% lossless!
            if (!TryProbeLocalChoiceTt(ws, hash, packedSpan, branchCold, out int ttSlot))
            {
                ws.ChoiceArena.DiscardReserved();
                if (ws.MeasurePhasePerformance)
                    ws.WavePackHashTicks += Stopwatch.GetTimestamp() - tPh;
                return;
            }
            structHash = config.EnableStructuralDedup ? HotHash.ComputeStructuralHash(packedSpan, branchCold) : 0UL;
            stagedHandle = ws.ChoiceArena.CommitReserved(written);
            if (ttSlot >= 0)
                RecordLocalChoiceTt(ws, ttSlot, hash, stagedHandle, branchCold);
        }
        if (ws.MeasurePhasePerformance)
            ws.WavePackHashTicks += Stopwatch.GetTimestamp() - tPh;

        long tEv = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotEvaluator.EvaluateState(
            in ws.WorkingState,
            branchCold,
            rules,
            in policy,
            in evalLookup,
            in summary,
            netPotionCostCenti,
            parent.ActionCount + 1,
            config.EvalMode,
            out HotEvalFeatures eval,
            computeStructSigs: config.ComputeStructSigs,
            relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
        if (ws.MeasurePhasePerformance)
            ws.WaveEvalTicks += Stopwatch.GetTimestamp() - tEv;

        bool tookExtraTurn = ws.WorkingState.PlayerTurnNumber > ws.ParentState.PlayerTurnNumber
            && ws.WorkingState.RoundNumber == ws.ParentState.RoundNumber;
        ws.ChoiceResolved[resolvedCount++] = new HotResolvedChoice
        {
            Prefix = pfx,
            StagedHandle = stagedHandle,
            Cold = branchCold,
            Hash = hash,
            StructuralHash = structHash,
            Summary = summary,
            Eval = eval,
            LookaheadScore = 0,
            LookaheadHpLost = summary.HpLost,
            LookaheadBoardInvestment = eval.BoardInvestment,
            LookaheadSetupScore = eval.SetupScore,
            HasLookahead = false,
            TookExtraTurn = tookExtraTurn,
            HandCount = ws.WorkingState.HandCount,
            LookaheadRank = ChoiceOutcomeRank(in summary, in eval, in policy),
        };
    }

    private static void CommitResolvedChoices(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        HotAction action,
        HotChoiceKind firstKind,
        bool isOptionalChoice,
        bool isEndTurnStartPrefix,
        int resolvedCount,
        int maxBranches,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        byte ambergrisDelta)
    {
        int maxPrefixLen = 0;
        for (int i = 0; i < resolvedCount; i++)
        {
            int len = ws.ChoiceResolved[i].Prefix.Count;
            if (len > maxPrefixLen)
                maxPrefixLen = len;
        }

        bool isStartTurn = parent.Turn == policy.StartTurnNumber;
        bool isMultiPickCommit = maxPrefixLen >= 2;
        bool isOptionalMultiPick = isMultiPickCommit && isOptionalChoice;
        bool isDrawPileMultiPick = isMultiPickCommit && !isOptionalChoice && firstKind == HotChoiceKind.DrawPile;
        int effectiveMaxBranches;
        if (isStartTurn && isMultiPickCommit)
        {
            int startTurnMultiFloor = config.ChoiceScreeningTier switch
            {
                1 => 20,
                2 => 24,
                3 => 28,
                _ => 36,
            };
            effectiveMaxBranches = Math.Max(maxBranches, startTurnMultiFloor);
        }
        else if (!isStartTurn && isOptionalMultiPick && action.Kind != HotActionKind.TurnSetup && config.ChoiceScreeningTier != 0)
        {
            int nonStartOptionalCap = config.ChoiceScreeningTier switch
            {
                1 => 10,
                2 => 12,
                _ => 14,
            };
            effectiveMaxBranches = Math.Min(maxBranches, nonStartOptionalCap);
        }
        else if (!isStartTurn && isDrawPileMultiPick && action.Kind != HotActionKind.TurnSetup
            && !(config.ChoiceScreeningTier == 0 && config.MaxOptionalPotionStrategicCost >= 0))
        {
            int nonStartDrawMultiCap = config.ChoiceScreeningTier switch
            {
                1 => 6,
                2 => 8,
                3 => 10,
                _ => maxBranches >= 36 ? 18 : 14,
            };
            effectiveMaxBranches = Math.Min(maxBranches, nonStartDrawMultiCap);
        }
        else
        {
            effectiveMaxBranches = maxBranches;
        }
        int cap = Math.Min(resolvedCount, effectiveMaxBranches);
        bool needsPruning = resolvedCount > cap;
        if (needsPruning)
        {
            ws.WaveBranchTruncations++;
            if (action.Kind != HotActionKind.TurnSetup && effectiveMaxBranches <= maxBranches)
            {
                if (firstKind == HotChoiceKind.HandCard)
                    ws.HitHandChoiceLimit = true;
                else
                    ws.HitPileChoiceLimit = true;
            }
        }

        bool isDelayedPileChoice = firstKind is HotChoiceKind.DrawPile or HotChoiceKind.DiscardPile or HotChoiceKind.ExhaustPile;

        int nextOptionalPaid = parent.OptionalPaidPotionCount + optionalPaidCountDelta;
        int nextPotionCost = parent.PotionStrategicCost + potionCostDelta;

        Span<int> selectedIndices = stackalloc int[HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity];
        int selectedCount;

        if (!config.EnableChoiceLookahead)
        {
            for (int i = 0; i < resolvedCount; i++)
                selectedIndices[i] = i;
            SortResolvedIndicesByPrimary(selectedIndices[..resolvedCount], ws.ChoiceResolved,
                criterion: config.EvalMode == HotEvalMode.BaseScoreOnly ? 1 : 0);
            selectedCount = cap;
        }
        else if (!needsPruning)
        {
            bool turnBoundaryRolloutsEnabled = config.EnableTurnBoundaryRollouts;
            bool runUnprunedProbe = resolvedCount >= 2
                && action.Kind != HotActionKind.TurnSetup
                && ((isStartTurn && isDelayedPileChoice && !isEndTurnStartPrefix && resolvedCount <= 12)
                    || (isEndTurnStartPrefix && !turnBoundaryRolloutsEnabled));

            if (runUnprunedProbe)
            {
                for (int i = 0; i < resolvedCount; i++)
                {
                    EvaluateResolvedChoiceLookahead(
                        ws,
                        in parent,
                        rules,
                        in policy,
                        in evalLookup,
                        in config,
                        nextPotionCost,
                        nextOptionalPaid,
                        maxTurnsAhead: 1,
                        isEndTurnStartPrefix: isEndTurnStartPrefix,
                        firstKind: firstKind,
                        isMultiPickCommit: isMultiPickCommit,
                        ref ws.ChoiceResolved[i]);
                }
            }

            selectedCount = resolvedCount;
            for (int i = 0; i < resolvedCount; i++)
                selectedIndices[i] = i;
            SortResolvedIndicesByPrimary(selectedIndices[..selectedCount], ws.ChoiceResolved);
        }
        else
        {
            int rawProbeBudget;
            if (!isStartTurn && isOptionalMultiPick && action.Kind != HotActionKind.TurnSetup && config.ChoiceScreeningTier != 0)
            {
                rawProbeBudget = config.ChoiceScreeningTier switch
                {
                    1 => Math.Max(14, cap + 4),
                    2 => Math.Max(16, cap + 4),
                    _ => Math.Max(18, cap + 4),
                };
            }
            else if (!isStartTurn && isDrawPileMultiPick && action.Kind != HotActionKind.TurnSetup
                && !(config.ChoiceScreeningTier == 0 && config.MaxOptionalPotionStrategicCost >= 0))
            {
                rawProbeBudget = config.ChoiceScreeningTier switch
                {
                    1 => Math.Max(8, cap + 2),
                    2 => Math.Max(10, cap + 2),
                    3 => Math.Max(12, cap + 2),
                    _ => maxBranches >= 36 ? Math.Max(24, cap + 6) : Math.Max(18, cap + 4),
                };
            }
            else if (config.ChoiceScreeningTier == 0 && config.MaxOptionalPotionStrategicCost >= 0)
            {
                rawProbeBudget = Math.Max(16, effectiveMaxBranches * 2);
            }
            else if (!isMultiPickCommit && firstKind == HotChoiceKind.DrawPile && config.ChoiceScreeningTier is 0 or 3)
            {
                // Preserve full 2x lookahead probe budget for single-pick DrawPile tutors in Stage 3 & 4
                // (e.g. large-deck tutors) so late-ranked tutor targets are never dropped.
                rawProbeBudget = Math.Max(16, effectiveMaxBranches * 2);
            }
            else if (config.ChoiceScreeningTier == 0)
            {
                rawProbeBudget = Math.Max(16, (effectiveMaxBranches * 3) / 2);
            }
            else
            {
                rawProbeBudget = Math.Max(12, cap + Math.Min(8, cap / 2));
            }
            int probeBudget = Math.Min(resolvedCount, rawProbeBudget);
            Span<int> probeIndices = stackalloc int[HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity];
            int probeCount;

            if (probeBudget >= resolvedCount)
            {
                probeCount = resolvedCount;
                for (int i = 0; i < resolvedCount; i++)
                    probeIndices[i] = i;
            }
            else
            {
                Span<byte> preFilterMarks = ws.ResolvedSelectedMarks.AsSpan(0, resolvedCount);
                PreFilterStaticProbeCandidates(
                    ws.ChoiceResolved,
                    resolvedCount,
                    probeBudget,
                    in policy,
                    preFilterMarks,
                    probeIndices,
                    out probeCount);
            }

            int probeMaxTurnsAhead = firstKind == HotChoiceKind.HandCard ? 0 : 1;
            for (int p = 0; p < probeCount; p++)
            {
                EvaluateResolvedChoiceLookahead(
                    ws,
                    in parent,
                    rules,
                    in policy,
                    in evalLookup,
                    in config,
                    nextPotionCost,
                    nextOptionalPaid,
                    probeMaxTurnsAhead,
                    isEndTurnStartPrefix: isEndTurnStartPrefix,
                    firstKind: firstKind,
                    isMultiPickCommit: isMultiPickCommit,
                    ref ws.ChoiceResolved[probeIndices[p]]);
            }

            // Domain-agnostic Depth-0 diversity + MAP-Elites choice shortlisting (zero card-ID hardcoding):
            // First guarantee 1 best Primary representative per distinct Depth-0 option (up to cap / 2),
            // then fill remaining slots via ~55% Lookahead/Primary, ~15% Immediate Eval, ~15% Survival, ~15% Investment.
            Span<byte> marks = ws.ResolvedSelectedMarks.AsSpan(0, resolvedCount);
            marks.Clear();
            selectedCount = 0;

            Span<int> probedPool = probeIndices[..probeCount];
            SortResolvedIndicesByPrimary(probedPool, ws.ChoiceResolved);

            int depth0Cap = cap / 2;
            if (depth0Cap > 0)
            {
                SelectDepth0RepresentativesFromSortedPool(
                    ws.ChoiceResolved,
                    probedPool,
                    marks,
                    depth0Cap,
                    selectedIndices,
                    ref selectedCount);
            }

            int remaining = cap - selectedCount;
            if (remaining > 0)
            {
                int primaryQuota = Math.Max(1, (remaining * 55 + 50) / 100);
                int immediateQuota = remaining >= 4 ? Math.Max(1, (remaining * 15) / 100) : 0;
                int survivalQuota = remaining >= 3 ? Math.Max(1, (remaining * 15) / 100) : 0;
                int investQuota = Math.Max(0, remaining - primaryQuota - immediateQuota - survivalQuota);

                SelectResolvedTopKFromPool(ws.ChoiceResolved, probedPool, marks, primaryQuota, 0, selectedIndices, ref selectedCount);
                SelectResolvedTopKFromPool(ws.ChoiceResolved, probedPool, marks, immediateQuota, 1, selectedIndices, ref selectedCount);
                SelectResolvedTopKFromPool(ws.ChoiceResolved, probedPool, marks, survivalQuota, 2, selectedIndices, ref selectedCount);
                SelectResolvedTopKFromPool(ws.ChoiceResolved, probedPool, marks, investQuota, 3, selectedIndices, ref selectedCount);

                if (selectedCount < cap)
                    SelectResolvedTopKFromPool(ws.ChoiceResolved, probedPool, marks, cap - selectedCount, 0, selectedIndices, ref selectedCount);
            }

            SortResolvedIndicesByPrimary(selectedIndices[..selectedCount], ws.ChoiceResolved);
        }

        if (needsPruning
            && action.Kind == HotActionKind.TurnSetup
            && HasUnsatisfiedHardPotionConstraint(parent.PotionMask, parent.ExplicitPotionCount, in policy))
        {
            EnsureTurnSetupPlayContinuationSelected(
                ws.ChoiceResolved,
                resolvedCount,
                ws.ParentState.PlayerTurnNumber,
                cap,
                selectedIndices,
                ref selectedCount);
        }

        int beforeFilled = CountFilledPotions(in ws.ParentState);

        if (selectedCount < resolvedCount)
        {
            Span<byte> emittedMarks = stackalloc byte[resolvedCount];
            emittedMarks.Clear();
            for (int sIdx = 0; sIdx < selectedCount; sIdx++)
                emittedMarks[selectedIndices[sIdx]] = 1;
            for (int i = 0; i < resolvedCount; i++)
            {
                if (emittedMarks[i] == 0)
                {
                    RecordDroppedResolvedChoiceBound(
                        ws,
                        in parent,
                        in ws.ChoiceResolved[i],
                        beforeFilled,
                        potionCostDelta,
                        potionSlotBit,
                        optionalPaidCountDelta,
                        explicitPotionDelta,
                        in policy,
                        in config);
                }
            }
        }

        for (int sIdx = 0; sIdx < selectedCount; sIdx++)
        {
            if (!ws.CanStageChild())
                break;
            ref readonly HotResolvedChoice cand = ref ws.ChoiceResolved[selectedIndices[sIdx]];
            if (!ws.CanStagePackedState(cand.StagedHandle.Length))
                continue;
            ws.ChoiceArena.GetSpan(cand.StagedHandle).CopyTo(ws.StagingArena.Reserve(cand.StagedHandle.Length));
            HotStateHandle emitted = ws.StagingArena.CommitReserved(cand.StagedHandle.Length);
            int afterFilled = Math.Max(0, Math.Min((int)ws.ParentState.PotionSlotCount, HotLimits.MaxPotions) - cand.Summary.EmptyPotionSlots);
            int totalConsumed = Math.Max(0, beforeFilled - afterFilled);
            byte autoPotionDelta = totalConsumed > explicitPotionDelta ? (byte)(totalConsumed - explicitPotionDelta) : (byte)0;
            byte totalPotionDelta = (byte)(explicitPotionDelta + autoPotionDelta);

            ReadOnlySpan<HotChoiceSelection> choiceSpan = cand.Prefix.AsSpan();
            int choiceOffset = choiceSpan.Length > 0 ? ws.AppendStagedChoices(choiceSpan) : -1;

            ws.AddStagedChild(new HotStagedChild
            {
                StagedHandle = emitted,
                Cold = cand.Cold,
                Hash = cand.Hash,
                StructuralHash = cand.StructuralHash,
                Summary = cand.Summary,
                Eval = cand.Eval,
                RolloutScore = cand.HasLookahead ? cand.LookaheadScore : 0,
                ChoiceOffset = choiceOffset,
                Action = action,
                ChoiceCount = (byte)choiceSpan.Length,
                PotionCostDelta = potionCostDelta,
                PotionSlotBit = potionSlotBit,
                PotionCountDelta = totalPotionDelta,
                ExplicitPotionDelta = explicitPotionDelta,
                OptionalPaidCountDelta = optionalPaidCountDelta,
                AmbergrisDelta = ambergrisDelta,
                Flags = (cand.HasLookahead ? HotNodeFlags.HasChoiceLookahead : HotNodeFlags.None)
                    | (cand.TookExtraTurn ? HotNodeFlags.TookExtraTurn : HotNodeFlags.None),
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeChoiceProbeCacheSlot(ulong keyLo, ulong keyHi, byte meta, int mask)
    {
        unchecked
        {
            ulong h = keyLo ^ (keyHi * 0xBF58476D1CE4E5B9UL) ^ ((ulong)meta * 0x94D049BB133111EBUL);
            h ^= h >> 29;
            return (int)(h & (uint)mask);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HotMiniRolloutResult ReconstructChoiceProbeResult(
        in HotChoiceProbeCacheEntry e,
        HotEvalMode evalMode,
        int netPotionCostCenti,
        int actionCount)
    {
        bool isVictory = (e.Flags & 1) != 0;
        bool isDefeat = (e.Flags & 2) != 0;
        bool isEventDefeat = (e.Flags & 4) != 0;
        bool hasTheftLoss = (e.Flags & 8) != 0;
        bool summaryIsVictory = (e.Flags & 16) != 0;

        long score = e.BaseScore;
        if (isDefeat)
        {
            // Defeat score is independent of netPotionCostCenti and actionCount.
        }
        else if (isEventDefeat)
        {
            score -= (long)netPotionCostCenti * HotEvaluator.HpWeightPerCenti;
        }
        else if (summaryIsVictory)
        {
            score -= (long)netPotionCostCenti * HotEvaluator.HpWeightPerCenti + (long)actionCount * 10L;
        }
        else
        {
            score -= (long)netPotionCostCenti * HotEvaluator.GetOngoingPotionWeightPerCenti(evalMode) + (long)actionCount * 5L;
        }

        return new HotMiniRolloutResult(
            score: score,
            hpLost: e.HpLost,
            boardInvestment: e.BoardInvestment,
            isVictory: isVictory,
            isDefeat: isDefeat,
            isEventDefeat: isEventDefeat,
            stepsExecuted: e.StepsExecuted,
            setupScore: e.SetupScore,
            strategyGoalHpCredit: e.StrategyGoalHpCredit,
            strategyGoalCount: e.StrategyGoalCount,
            hasTheftLoss: hasTheftLoss,
            deathSaveUseCount: e.DeathSaveUseCount,
            summaryIsVictory: summaryIsVictory);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HotMiniRolloutResult ApplyChoiceProbeOffsets(
        in HotMiniRolloutResult baseProbe,
        HotEvalMode evalMode,
        int netPotionCostCenti,
        int actionCount)
    {
        if (netPotionCostCenti == 0 && actionCount == 0)
            return baseProbe;

        long score = baseProbe.Score;
        if (baseProbe.IsDefeat)
        {
            // unchanged
        }
        else if (baseProbe.IsEventDefeat)
        {
            score -= (long)netPotionCostCenti * HotEvaluator.HpWeightPerCenti;
        }
        else if (baseProbe.SummaryIsVictory)
        {
            score -= (long)netPotionCostCenti * HotEvaluator.HpWeightPerCenti + (long)actionCount * 10L;
        }
        else
        {
            score -= (long)netPotionCostCenti * HotEvaluator.GetOngoingPotionWeightPerCenti(evalMode) + (long)actionCount * 5L;
        }

        return new HotMiniRolloutResult(
            score: score,
            hpLost: baseProbe.HpLost,
            boardInvestment: baseProbe.BoardInvestment,
            isVictory: baseProbe.IsVictory,
            isDefeat: baseProbe.IsDefeat,
            isEventDefeat: baseProbe.IsEventDefeat,
            stepsExecuted: baseProbe.StepsExecuted,
            setupScore: baseProbe.SetupScore,
            strategyGoalHpCredit: baseProbe.StrategyGoalHpCredit,
            strategyGoalCount: baseProbe.StrategyGoalCount,
            hasTheftLoss: baseProbe.HasTheftLoss,
            deathSaveUseCount: baseProbe.DeathSaveUseCount,
            summaryIsVictory: baseProbe.SummaryIsVictory);
    }

    private static bool TryLookupChoiceProbeCache(
        HotExpansionWorkspace ws,
        ulong keyLo,
        ulong keyHi,
        byte meta,
        HotEvalMode evalMode,
        int netPotionCostCenti,
        int actionCount,
        out HotMiniRolloutResult result)
    {
        HotChoiceProbeCacheEntry[]? local = ws.LocalProbeCache;
        if (local != null)
        {
            int lSlot = ComputeChoiceProbeCacheSlot(keyLo, keyHi, meta, HotExpansionWorkspace.LocalProbeCacheMask);
            ref readonly HotChoiceProbeCacheEntry le = ref local[lSlot];
            if (le.LocalGen == ws.LocalProbeGen && le.Meta == meta && le.KeyLo == keyLo && le.KeyHi == keyHi)
            {
                result = ReconstructChoiceProbeResult(in le, evalMode, netPotionCostCenti, actionCount);
                return true;
            }
        }

        HotChoiceProbeCacheEntry[]? shared = ws.SharedProbeCacheView;
        if (shared != null)
        {
            int baseIdx = ComputeChoiceProbeCacheSlot(keyLo, keyHi, meta, SharedProbeCacheSetMask) << 1;
            ref readonly HotChoiceProbeCacheEntry se0 = ref shared[baseIdx];
            if (se0.Meta == meta && se0.KeyLo == keyLo && se0.KeyHi == keyHi)
            {
                result = ReconstructChoiceProbeResult(in se0, evalMode, netPotionCostCenti, actionCount);
                return true;
            }
            ref readonly HotChoiceProbeCacheEntry se1 = ref shared[baseIdx + 1];
            if (se1.Meta == meta && se1.KeyLo == keyLo && se1.KeyHi == keyHi)
            {
                result = ReconstructChoiceProbeResult(in se1, evalMode, netPotionCostCenti, actionCount);
                return true;
            }
        }

        result = default;
        return false;
    }

    private static void RecordChoiceProbeCacheMiss(
        HotExpansionWorkspace ws,
        ulong keyLo,
        ulong keyHi,
        byte meta,
        in HotMiniRolloutResult baseProbe)
    {
        byte flags = 0;
        if (baseProbe.IsVictory) flags |= 1;
        if (baseProbe.IsDefeat) flags |= 2;
        if (baseProbe.IsEventDefeat) flags |= 4;
        if (baseProbe.HasTheftLoss) flags |= 8;
        if (baseProbe.SummaryIsVictory) flags |= 16;

        HotChoiceProbeCacheEntry entry = new()
        {
            KeyLo = keyLo,
            KeyHi = keyHi,
            BaseScore = baseProbe.Score,
            HpLost = baseProbe.HpLost,
            BoardInvestment = baseProbe.BoardInvestment,
            SetupScore = baseProbe.SetupScore,
            StrategyGoalHpCredit = baseProbe.StrategyGoalHpCredit,
            StrategyGoalCount = baseProbe.StrategyGoalCount,
            StepsExecuted = (ushort)Math.Clamp(baseProbe.StepsExecuted, 0, ushort.MaxValue),
            Meta = meta,
            Flags = flags,
            DeathSaveUseCount = baseProbe.DeathSaveUseCount,
            LocalGen = 0,
        };

        ws.AddPendingProbeEntry(in entry);

        HotChoiceProbeCacheEntry[]? local = ws.LocalProbeCache;
        if (local == null)
        {
            local = new HotChoiceProbeCacheEntry[HotExpansionWorkspace.LocalProbeCacheSize];
            ws.LocalProbeCache = local;
            ws.LocalProbeGen = 1;
        }
        entry.LocalGen = ws.LocalProbeGen;
        int lSlot = ComputeChoiceProbeCacheSlot(keyLo, keyHi, meta, HotExpansionWorkspace.LocalProbeCacheMask);
        local[lSlot] = entry;
    }

    private static HotMiniRolloutResult EvaluateChoiceProbeFromWorkingState(
        HotExpansionWorkspace ws,
        ref CombatHotState workingState,
        ref HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        HotEvalMode evalMode,
        int maxTurnsAhead,
        int netPotionCostCenti,
        int actionCount,
        bool relaxRunEndingOngoingHp = false)
    {
        int clampedTurns = Math.Clamp(maxTurnsAhead, 0, 4);
        bool effectiveRelax = relaxRunEndingOngoingHp && policy.StrategicBossHpRelief == BossHpRelief.RunEnding;
        byte meta = (byte)(0x80 | (effectiveRelax ? 0x40 : 0) | (((int)evalMode & 0x7) << 3) | (clampedTurns & 0x7));
        byte[] packBuf = ws.ChoiceProbePackBuf ??= new byte[HotLimits.MaxPackedStateBytes];
        int written = HotStatePacker.Pack(ref workingState, ref cold, packBuf, canonicalize: true);
        HotHash128 stateHash = HotHash.ComputeHash(packBuf.AsSpan(0, written), cold);

        ulong policyFp = ws.PolicyFingerprint;
        ulong keyLo = stateHash.Lo ^ policyFp;
        ulong keyHi = stateHash.Hi ^ unchecked(policyFp * 0x9E3779B97F4A7C15UL);

        if (TryLookupChoiceProbeCache(ws, keyLo, keyHi, meta, evalMode, netPotionCostCenti, actionCount, out HotMiniRolloutResult cached))
            return cached;

        AssignDeterministicCardUids(ref workingState);
        HotMiniRolloutResult baseProbe = HotRolloutEvaluator.EvaluateChoiceProbeInPlace(
            ref workingState,
            ref ws.ChoiceProbePreStepState,
            cold,
            ws.ChoiceProbeScratch,
            ws.ChoiceProbeActionBuf,
            ws.ChoiceProbeChoiceBuf,
            rules,
            in policy,
            in evalLookup,
            evalMode,
            maxTurnsAhead: clampedTurns,
            parentNetPotionCostCenti: 0,
            parentActionCount: 0,
            relaxRunEndingOngoingHp: relaxRunEndingOngoingHp);

        RecordChoiceProbeCacheMiss(ws, keyLo, keyHi, meta, in baseProbe);
        return ApplyChoiceProbeOffsets(in baseProbe, evalMode, netPotionCostCenti, actionCount);
    }

    private static void EvaluateResolvedChoiceLookahead(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        int nextPotionCost,
        int nextOptionalPaid,
        int maxTurnsAhead,
        bool isEndTurnStartPrefix,
        HotChoiceKind firstKind,
        bool isMultiPickCommit,
        ref HotResolvedChoice cand)
    {
        int effectiveTurnsAhead = maxTurnsAhead;
        if (effectiveTurnsAhead > 0
            && isMultiPickCommit
            && config.ChoiceScreeningTier is 1 or 2
            && !isEndTurnStartPrefix
            && firstKind != HotChoiceKind.HandCard
            && cand.HandCount > ws.ParentState.HandCount
            && (cand.Summary.Energy > 0 || cand.Summary.Stars > 0))
        {
            // For early-stage multi-pick pile tutors (e.g. Dredge) that place cards directly into Hand
            // while playable resources remain, a same-turn rollout already exercises the tutored play,
            // while single-pick DrawPile tutors (e.g. Wish) keep full 1-turn lookahead fidelity.
            effectiveTurnsAhead = 0;
        }

        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            nextPotionCost,
            nextOptionalPaid,
            in policy);
        int actionCount = parent.ActionCount + 1;
        int clampedTurns = Math.Clamp(effectiveTurnsAhead, 0, 4);
        bool effectiveRelax = config.RelaxRunEndingOngoingHp && policy.StrategicBossHpRelief == BossHpRelief.RunEnding;
        byte meta = (byte)(0x80 | (effectiveRelax ? 0x40 : 0) | (((int)config.EvalMode & 0x7) << 3) | (clampedTurns & 0x7));
        ulong policyFp = ws.PolicyFingerprint;
        ulong keyLo = cand.Hash.Lo ^ policyFp;
        ulong keyHi = cand.Hash.Hi ^ unchecked(policyFp * 0x9E3779B97F4A7C15UL);

        long tCp = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        if (!TryLookupChoiceProbeCache(ws, keyLo, keyHi, meta, config.EvalMode, netPotionCostCenti, actionCount, out HotMiniRolloutResult probe))
        {
            HotStatePacker.Unpack(ws.ChoiceArena.GetSpan(cand.StagedHandle), ref ws.ChoiceProbeState);
            AssignDeterministicCardUids(ref ws.ChoiceProbeState);

            HotMiniRolloutResult baseProbe = HotRolloutEvaluator.EvaluateChoiceProbeInPlace(
                ref ws.ChoiceProbeState,
                ref ws.ChoiceProbePreStepState,
                cand.Cold,
                ws.ChoiceProbeScratch,
                ws.ChoiceProbeActionBuf,
                ws.ChoiceProbeChoiceBuf,
                rules,
                in policy,
                in evalLookup,
                config.EvalMode,
                maxTurnsAhead: clampedTurns,
                parentNetPotionCostCenti: 0,
                parentActionCount: 0,
                relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);

            RecordChoiceProbeCacheMiss(ws, keyLo, keyHi, meta, in baseProbe);
            probe = ApplyChoiceProbeOffsets(in baseProbe, config.EvalMode, netPotionCostCenti, actionCount);
        }
        if (ws.MeasurePhasePerformance)
            ws.WaveChoiceProbeTicks += Stopwatch.GetTimestamp() - tCp;

        cand.LookaheadScore = EncodeProbeRankScore(in probe, in policy);
        cand.LookaheadHpLost = probe.HpLost;
        cand.LookaheadBoardInvestment = probe.BoardInvestment;
        cand.LookaheadSetupScore = probe.SetupScore;
        cand.LookaheadRank = ProbeOutcomeRank(in probe, in policy);
        cand.HasLookahead = true;
    }

    private static void PreFilterStaticProbeCandidates(
        HotResolvedChoice[] resolved,
        int resolvedCount,
        int probeBudget,
        in HotSearchPolicy policy,
        Span<byte> marks,
        Span<int> probeIndices,
        out int probeCount)
    {
        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        marks.Clear();
        probeCount = 0;

        Span<int> staticOrder = stackalloc int[HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity];
        Span<int> orderedSlice = staticOrder[..resolvedCount];
        for (int i = 0; i < resolvedCount; i++)
            orderedSlice[i] = i;
        SortResolvedIndicesByStatic(orderedSlice, resolved, in policy);

        // 1) Guarantee at least 1 best static representative per distinct Depth-0 option while reserving
        //    at least ~35% (min 6) of probeBudget for immediate Eval, Survival, and BoardInvestment+Setup.
        int minNicheReserve = Math.Max(6, (probeBudget * 35) / 100);
        int depth0ProbeCap = Math.Clamp(probeBudget - minNicheReserve, 0, probeBudget);
        SelectDepth0RepresentativesFromSortedPool(
            resolved,
            orderedSlice,
            marks,
            depth0ProbeCap,
            probeIndices,
            ref probeCount);

        // 2) Fill remaining probe slots across static Eval.Score, Survival (min HpLost), and BoardInvestment+Setup.
        int remaining = probeBudget - probeCount;
        if (remaining > 0)
        {
            int survQuota = remaining >= 3 ? Math.Max(1, (remaining * 25 + 50) / 100) : 0;
            int invQuota = remaining >= 2 ? Math.Max(1, (remaining * 25 + 50) / 100) : 0;
            int evalQuota = Math.Max(0, remaining - survQuota - invQuota);

            SelectResolvedStaticTopK(resolved, resolvedCount, marks, evalQuota, 0, in policy, probeIndices, ref probeCount);
            SelectResolvedStaticTopK(resolved, resolvedCount, marks, survQuota, 1, in policy, probeIndices, ref probeCount);
            SelectResolvedStaticTopK(resolved, resolvedCount, marks, invQuota, 2, in policy, probeIndices, ref probeCount);

            if (probeCount < probeBudget)
                SelectResolvedStaticTopK(resolved, resolvedCount, marks, probeBudget - probeCount, 0, in policy, probeIndices, ref probeCount);
        }
    }

    private static void SelectDepth0RepresentativesFromSortedPool(
        HotResolvedChoice[] resolved,
        ReadOnlySpan<int> sortedPool,
        Span<byte> marks,
        int maxTake,
        Span<int> dst,
        ref int dstCount)
    {
        if (maxTake <= 0 || sortedPool.Length == 0)
            return;

        Span<HotChoiceSelection> seenDepth0 = stackalloc HotChoiceSelection[HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity];
        int seenCount = 0;

        for (int i = 0; i < sortedPool.Length && seenCount < maxTake; i++)
        {
            int idx = sortedPool[i];
            if (marks[idx] != 0)
                continue;

            HotChoiceSelection d0 = GetDepth0Selection(in resolved[idx]);
            if (ContainsChoiceSelection(seenDepth0[..seenCount], d0))
                continue;

            seenDepth0[seenCount++] = d0;
            marks[idx] = 1;
            dst[dstCount++] = idx;
        }
    }

    private static void SelectResolvedStaticTopK(
        HotResolvedChoice[] resolved,
        int count,
        Span<byte> marks,
        int take,
        int staticCriterion,
        in HotSearchPolicy policy,
        Span<int> dst,
        ref int dstCount)
    {
        for (int k = 0; k < take; k++)
        {
            int bestIdx = -1;
            for (int i = 0; i < count; i++)
            {
                if (marks[i] != 0)
                    continue;
                if (bestIdx < 0 || CompareResolvedStatic(in resolved[i], in resolved[bestIdx], staticCriterion, in policy) < 0)
                    bestIdx = i;
            }
            if (bestIdx < 0)
                break;
            marks[bestIdx] = 1;
            dst[dstCount++] = bestIdx;
        }
    }

    private static void SortResolvedIndicesByStatic(Span<int> indices, HotResolvedChoice[] resolved, in HotSearchPolicy policy)
    {
        for (int i = 1; i < indices.Length; i++)
        {
            int key = indices[i];
            int j = i - 1;
            while (j >= 0 && CompareResolvedStatic(in resolved[key], in resolved[indices[j]], staticCriterion: 0, in policy) < 0)
            {
                indices[j + 1] = indices[j];
                j--;
            }
            indices[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareResolvedStatic(in HotResolvedChoice a, in HotResolvedChoice b, int staticCriterion, in HotSearchPolicy policy)
    {
        int cmp = ChoiceOutcomeRank(in b.Summary, in b.Eval, in policy)
            .CompareTo(ChoiceOutcomeRank(in a.Summary, in a.Eval, in policy));
        if (cmp != 0) return cmp;

        switch (staticCriterion)
        {
            case 1: // Static survival (alive > defeat, min HpLost, max EffectiveDefense)
                cmp = a.Summary.IsDefeat.CompareTo(b.Summary.IsDefeat);
                if (cmp != 0) return cmp;
                cmp = a.Summary.HpLost.CompareTo(b.Summary.HpLost);
                if (cmp != 0) return cmp;
                cmp = b.Eval.EffectiveDefense.CompareTo(a.Eval.EffectiveDefense);
                if (cmp != 0) return cmp;
                break;
            case 2: // Static board investment + setup + optionality
            {
                long aInvest = (long)a.Eval.BoardInvestment * 16_000L + (long)a.Eval.SetupScore * 18_000L;
                long bInvest = (long)b.Eval.BoardInvestment * 16_000L + (long)b.Eval.SetupScore * 18_000L;
                cmp = bInvest.CompareTo(aInvest);
                if (cmp != 0) return cmp;
                cmp = b.Eval.OptionalityScore.CompareTo(a.Eval.OptionalityScore);
                if (cmp != 0) return cmp;
                break;
            }
        }

        cmp = b.Eval.Score.CompareTo(a.Eval.Score);
        if (cmp != 0) return cmp;
        cmp = a.Hash.Lo.CompareTo(b.Hash.Lo);
        if (cmp != 0) return cmp;
        return a.Hash.Hi.CompareTo(b.Hash.Hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HotChoiceSelection GetDepth0Selection(in HotResolvedChoice cand)
    {
        ReadOnlySpan<HotChoiceSelection> span = cand.Prefix.AsSpan();
        return span.Length > 0 ? span[0] : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsChoiceSelection(ReadOnlySpan<HotChoiceSelection> span, HotChoiceSelection value)
    {
        for (int i = 0; i < span.Length; i++)
        {
            HotChoiceSelection s = span[i];
            if (s.Kind == value.Kind
                && s.CardUidOrIndex == value.CardUidOrIndex
                && s.CardDefId == value.CardDefId)
            {
                return true;
            }
        }
        return false;
    }

    private static void SelectResolvedTopKFromPool(
        HotResolvedChoice[] resolved,
        ReadOnlySpan<int> pool,
        Span<byte> marks,
        int take,
        int criterion,
        Span<int> dst,
        ref int dstCount)
    {
        for (int k = 0; k < take; k++)
        {
            int bestIdx = -1;
            for (int p = 0; p < pool.Length; p++)
            {
                int idx = pool[p];
                if (marks[idx] != 0)
                    continue;
                if (bestIdx < 0 || CompareResolved(in resolved[idx], in resolved[bestIdx], criterion) < 0)
                    bestIdx = idx;
            }
            if (bestIdx < 0)
                break;
            marks[bestIdx] = 1;
            dst[dstCount++] = bestIdx;
        }
    }

    private static void SortResolvedIndicesByPrimary(Span<int> indices, HotResolvedChoice[] resolved, int criterion = 0)
    {
        for (int i = 1; i < indices.Length; i++)
        {
            int key = indices[i];
            int j = i - 1;
            while (j >= 0 && CompareResolved(in resolved[key], in resolved[indices[j]], criterion) < 0)
            {
                indices[j + 1] = indices[j];
                j--;
            }
            indices[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareResolved(in HotResolvedChoice a, in HotResolvedChoice b, int criterion)
    {
        int cmp = b.LookaheadRank.CompareTo(a.LookaheadRank);
        if (cmp != 0) return cmp;
        switch (criterion)
        {
            case 1: // Immediate static eval
                cmp = b.Eval.Score.CompareTo(a.Eval.Score);
                if (cmp != 0) return cmp;
                break;
            case 2: // Survival (min lookahead HP lost)
                cmp = a.LookaheadHpLost.CompareTo(b.LookaheadHpLost);
                if (cmp != 0) return cmp;
                cmp = a.Summary.HpLost.CompareTo(b.Summary.HpLost);
                if (cmp != 0) return cmp;
                break;
            case 3: // Persistent board investment + SetupScore + optionality (aligned with HotBeamRetention Niche 4)
            {
                long aLookInvest = (long)a.LookaheadBoardInvestment * 16_000L + (long)a.LookaheadSetupScore * 18_000L;
                long bLookInvest = (long)b.LookaheadBoardInvestment * 16_000L + (long)b.LookaheadSetupScore * 18_000L;
                cmp = bLookInvest.CompareTo(aLookInvest);
                if (cmp != 0) return cmp;
                long aEvalInvest = (long)a.Eval.BoardInvestment * 16_000L + (long)a.Eval.SetupScore * 18_000L;
                long bEvalInvest = (long)b.Eval.BoardInvestment * 16_000L + (long)b.Eval.SetupScore * 18_000L;
                cmp = bEvalInvest.CompareTo(aEvalInvest);
                if (cmp != 0) return cmp;
                cmp = b.Eval.OptionalityScore.CompareTo(a.Eval.OptionalityScore);
                if (cmp != 0) return cmp;
                break;
            }
        }

        // Primary criterion & tie-break: Victory -> HasLookahead -> LookaheadScore -> Immediate Eval -> deterministic Hash.
        if (a.HasLookahead != b.HasLookahead)
            return b.HasLookahead.CompareTo(a.HasLookahead);
        if (a.HasLookahead)
        {
            cmp = b.LookaheadScore.CompareTo(a.LookaheadScore);
            if (cmp != 0) return cmp;
        }
        cmp = b.Eval.Score.CompareTo(a.Eval.Score);
        if (cmp != 0) return cmp;
        cmp = a.Hash.Lo.CompareTo(b.Hash.Lo);
        if (cmp != 0) return cmp;
        return a.Hash.Hi.CompareTo(b.Hash.Hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EncodeProbeRankScore(in HotMiniRolloutResult probe, in HotSearchPolicy policy)
        => ProbeOutcomeRank(in probe, in policy) * 50_000_000_000_000L
            + Math.Clamp(probe.Score, -20_000_000_000_000L, 20_000_000_000_000L);

    private static ushort ProbeOutcomeRank(in HotMiniRolloutResult probe, in HotSearchPolicy policy)
        => HotOutcomeRank.Get(probe.IsVictory, probe.IsDefeat, probe.IsEventDefeat, probe.DeathSaveUseCount,
            policy.TheftPolicy == SolverTheftPolicy.PreserveResources && probe.HasTheftLoss);

    private static ushort ChoiceOutcomeRank(in HotFastSummary summary, in HotEvalFeatures eval, in HotSearchPolicy policy)
    {
        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        bool won = summary.IsVictory
            && (!policy.HasCardPlayTargets || summary.AllCardPlayTargetsSatisfied);
        return HotOutcomeRank.Get(won, summary.IsDefeat, summary.IsEventDefeat, summary.DeathSaveUseCount,
            preserveTheft && (eval.HasTheftEscaped || summary.ForfeitsGold || (summary.IsVictory && summary.OutstandingStolen > 0)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryProbeLocalChoiceTt(
        HotExpansionWorkspace ws,
        HotHash128 hash,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        out int insertSlot)
    {
        int slot = (int)(hash.Lo & HotExpansionWorkspace.ChoiceTtMask);
        for (int probe = 0; probe < HotExpansionWorkspace.ChoiceTtSize; probe++)
        {
            if (ws.LocalChoiceTtUsed[slot] == 0)
            {
                insertSlot = slot;
                return true;
            }
            if (ws.LocalChoiceTt[slot] == hash)
            {
                HotStateHandle existingHandle = ws.LocalChoiceTtHandles[slot];
                if (existingHandle.Length == candidatePacked.Length
                    && HotHash.PackedEquals(
                        candidatePacked,
                        candidateCold,
                        ws.ChoiceArena.GetSpan(existingHandle),
                        ws.LocalChoiceTtColds[slot]))
                {
                    insertSlot = -1;
                    return false;
                }
            }
            slot = (slot + 1) & HotExpansionWorkspace.ChoiceTtMask;
        }
        insertSlot = -1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordLocalChoiceTt(
        HotExpansionWorkspace ws,
        int slot,
        HotHash128 hash,
        HotStateHandle handle,
        HotColdSidecar? cold)
    {
        ws.LocalChoiceTtUsed[slot] = 1;
        ws.LocalChoiceTt[slot] = hash;
        ws.LocalChoiceTtHandles[slot] = handle;
        ws.LocalChoiceTtColds[slot] = cold;
        if (cold != null)
            ws.LocalChoiceTtHasCold = true;
    }

    private static void SortChoiceOptionsByUid(Span<HotChoiceSelection> opts)
    {
        for (int i = 1; i < opts.Length; i++)
        {
            HotChoiceSelection key = opts[i];
            int j = i - 1;
            while (j >= 0 && opts[j].CardUidOrIndex > key.CardUidOrIndex)
            {
                opts[j + 1] = opts[j];
                j--;
            }
            opts[j + 1] = key;
        }
    }

    private static void SortPrefixSelectionsByUid(ref HotChoicePrefix pfx)
    {
        int count = pfx.Count;
        for (int i = 1; i < count; i++)
        {
            HotChoiceSelection key = pfx.Selections[i];
            int j = i - 1;
            while (j >= 0 && pfx.Selections[j].CardUidOrIndex > key.CardUidOrIndex)
            {
                pfx.Selections[j + 1] = pfx.Selections[j];
                j--;
            }
            pfx.Selections[j + 1] = key;
        }
    }

    private static void SortMarginalIndicesDescending(Span<int> order, long[] scores, HotChoiceSelection[] opts)
    {
        for (int i = 1; i < order.Length; i++)
        {
            int key = order[i];
            long keyScore = scores[key];
            ushort keyUid = opts[key].CardUidOrIndex;
            int j = i - 1;
            while (j >= 0 && (scores[order[j]] < keyScore
                || (scores[order[j]] == keyScore && opts[order[j]].CardUidOrIndex > keyUid)))
            {
                order[j + 1] = order[j];
                j--;
            }
            order[j + 1] = key;
        }
    }

    private static void RecordDroppedParentBound(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in HotSearchPolicy policy,
        in HotWaveExpansionConfig config,
        bool paidActionOnly)
    {
        if (parent.IsDefeat || parent.IsEventDefeat)
            return;

        ws.WaveDroppedAnyUnprovenWin = true;
        bool needZero = !paidActionOnly
            && parent.OptionalPaidPotionCount == 0
            && ws.WaveDroppedZeroPaidBound.IsBounded;
        bool needPaid = config.AllowPaidOptionalPotionsInContinuation
            && ws.WaveDroppedPaidBound.IsBounded;
        if (!needZero && !needPaid)
            return;

        int activeRegenStacks = 0;
        ushort regenDefId = policy.RegenPowerDefId;
        if (regenDefId != 0)
        {
            int powerCount = ws.ParentState.PowerCount;
            for (int i = 0; i < powerCount; i++)
            {
                ref readonly HotPower p = ref ws.ParentState.Powers[i];
                if (p.OwnerSlot == 0 && p.PowerDefId == regenDefId)
                    activeRegenStacks += p.Amount;
            }
        }

        int parentMaxHp = ws.ParentState.Player.MaxHp;
        ushort generatedMask = ws.ParentState.CombatGeneratedPotionMask;
        bool forfeitsGold = (parent.Flags & HotNodeFlags.ForfeitsGold) != 0;

        if (needZero)
        {
            HotTrackUpperBound zBound = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                playerHp: parent.PlayerHp,
                playerMaxHp: parentMaxHp,
                deathSaveUseCount: parent.DeathSaveUseCount,
                potionInventoryCreditHp: parent.PotionInventoryCreditHp,
                emptyPotionSlots: parent.EmptyPotionSlots,
                potionMask: parent.PotionMask,
                optionalPaidPotionCount: parent.OptionalPaidPotionCount,
                hpLost: parent.HpLost,
                potionCount: parent.PotionCount,
                turn: parent.Turn,
                forfeitsGold: forfeitsGold,
                outstandingStolen: parent.OutstandingStolen,
                isVictory: false,
                isDefeatOrEventDefeat: false,
                enemyHp: 0,
                score: long.MaxValue,
                in policy,
                activeRegenStacks: activeRegenStacks,
                combatGeneratedPotionMask: generatedMask,
                playerMaxHpOverflowed: false,
                currentExplicitPotionCount: parent.ExplicitPotionCount,
                maxPotionUses: config.MaxPotionUses,
                maxOptionalPaidPotions: config.MaxOptionalPaidPotions,
                subtreeHazards: (HotSubtreeHazardFlags)parent.SubtreeHazardFlags,
                nodeGrowthHpCredit: parent.GrowthHpCredit,
                nodeAlchemizeCount: parent.AlchemizeCount,
                nodeGrowthRewardCount: parent.GrowthRewardCount);
            ws.WaveDroppedZeroPaidBound = HotTrackUpperBound.UnionOf(in ws.WaveDroppedZeroPaidBound, in zBound);
        }

        if (needPaid)
        {
            HotTrackUpperBound pBound = HotEconomicUpperBounds.ComputePaidTrackNodeBound(
                playerHp: parent.PlayerHp,
                playerMaxHp: parentMaxHp,
                deathSaveUseCount: parent.DeathSaveUseCount,
                potionInventoryCreditHp: parent.PotionInventoryCreditHp,
                emptyPotionSlots: parent.EmptyPotionSlots,
                potionMask: parent.PotionMask,
                optionalPaidPotionCount: parent.OptionalPaidPotionCount,
                potionStrategicCost: parent.PotionStrategicCost,
                hpLost: parent.HpLost,
                potionCount: parent.PotionCount,
                turn: parent.Turn,
                forfeitsGold: forfeitsGold,
                outstandingStolen: parent.OutstandingStolen,
                isVictory: false,
                isDefeatOrEventDefeat: false,
                enemyHp: 0,
                score: long.MaxValue,
                in policy,
                activeRegenStacks: activeRegenStacks,
                combatGeneratedPotionMask: generatedMask,
                playerMaxHpOverflowed: false,
                currentExplicitPotionCount: parent.ExplicitPotionCount,
                maxPotionUses: config.MaxPotionUses,
                maxOptionalPaidPotions: config.MaxOptionalPaidPotions,
                subtreeHazards: (HotSubtreeHazardFlags)parent.SubtreeHazardFlags,
                nodeGrowthHpCredit: parent.GrowthHpCredit,
                nodeAlchemizeCount: parent.AlchemizeCount,
                nodeGrowthRewardCount: parent.GrowthRewardCount);
            ws.WaveDroppedPaidBound = HotTrackUpperBound.UnionOf(in ws.WaveDroppedPaidBound, in pBound);
        }
    }

    private static void RecordDroppedResolvedChoiceBound(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in HotResolvedChoice cand,
        int beforeFilled,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        in HotSearchPolicy policy,
        in HotWaveExpansionConfig config)
    {
        if (cand.Summary.IsDefeat || cand.Summary.IsEventDefeat)
            return;

        ws.WaveDroppedAnyUnprovenWin = true;

        byte candOptionalPaid = (byte)Math.Min(byte.MaxValue, parent.OptionalPaidPotionCount + optionalPaidCountDelta);
        bool needZero = candOptionalPaid == 0 && ws.WaveDroppedZeroPaidBound.IsBounded;
        bool needPaid = config.AllowPaidOptionalPotionsInContinuation
            && ws.WaveDroppedPaidBound.IsBounded
            && !(cand.Summary.IsVictory && candOptionalPaid == 0);
        if (!needZero && !needPaid)
            return;

        int afterFilled = Math.Max(0, Math.Min((int)ws.ParentState.PotionSlotCount, HotLimits.MaxPotions) - cand.Summary.EmptyPotionSlots);
        int totalConsumed = Math.Max(0, beforeFilled - afterFilled);
        byte autoPotionDelta = totalConsumed > explicitPotionDelta ? (byte)(totalConsumed - explicitPotionDelta) : (byte)0;
        byte totalPotionDelta = (byte)(explicitPotionDelta + autoPotionDelta);
        int candPotionCount = Math.Min(byte.MaxValue, parent.PotionCount + totalPotionDelta);
        int candExplicitPotionCount = Math.Min(byte.MaxValue, parent.ExplicitPotionCount + explicitPotionDelta);
        ushort candPotionMask = (ushort)(parent.PotionMask | potionSlotBit);
        int candPotionCost = parent.PotionStrategicCost + potionCostDelta;
        bool isVictory = cand.Summary.IsVictory;

        if (needZero)
        {
            HotTrackUpperBound zBound = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                playerHp: cand.Summary.PlayerHp,
                playerMaxHp: cand.Summary.PlayerMaxHp,
                deathSaveUseCount: cand.Summary.DeathSaveUseCount,
                potionInventoryCreditHp: cand.Summary.PotionInventoryCreditHp,
                emptyPotionSlots: cand.Summary.EmptyPotionSlots,
                potionMask: candPotionMask,
                optionalPaidPotionCount: candOptionalPaid,
                hpLost: cand.Summary.HpLost,
                potionCount: candPotionCount,
                turn: cand.Summary.Turn,
                forfeitsGold: cand.Summary.ForfeitsGold,
                outstandingStolen: cand.Summary.OutstandingStolen,
                isVictory: isVictory,
                isDefeatOrEventDefeat: false,
                enemyHp: cand.Summary.EnemyHpSum,
                score: cand.Eval.Score,
                in policy,
                activeRegenStacks: cand.Summary.ActiveRegenStacks,
                combatGeneratedPotionMask: cand.Summary.CombatGeneratedPotionMask,
                playerMaxHpOverflowed: false,
                currentExplicitPotionCount: candExplicitPotionCount,
                maxPotionUses: config.MaxPotionUses,
                maxOptionalPaidPotions: config.MaxOptionalPaidPotions,
                subtreeHazards: cand.Summary.SubtreeHazardFlags,
                nodeGrowthHpCredit: cand.Summary.GrowthHpCredit,
                nodeAlchemizeCount: cand.Summary.AlchemizeCount,
                nodeGrowthRewardCount: cand.Summary.GrowthRewardCount);
            ws.WaveDroppedZeroPaidBound = HotTrackUpperBound.UnionOf(in ws.WaveDroppedZeroPaidBound, in zBound);
        }

        if (needPaid)
        {
            HotTrackUpperBound pBound = HotEconomicUpperBounds.ComputePaidTrackNodeBound(
                playerHp: cand.Summary.PlayerHp,
                playerMaxHp: cand.Summary.PlayerMaxHp,
                deathSaveUseCount: cand.Summary.DeathSaveUseCount,
                potionInventoryCreditHp: cand.Summary.PotionInventoryCreditHp,
                emptyPotionSlots: cand.Summary.EmptyPotionSlots,
                potionMask: candPotionMask,
                optionalPaidPotionCount: candOptionalPaid,
                potionStrategicCost: candPotionCost,
                hpLost: cand.Summary.HpLost,
                potionCount: candPotionCount,
                turn: cand.Summary.Turn,
                forfeitsGold: cand.Summary.ForfeitsGold,
                outstandingStolen: cand.Summary.OutstandingStolen,
                isVictory: isVictory,
                isDefeatOrEventDefeat: false,
                enemyHp: cand.Summary.EnemyHpSum,
                score: cand.Eval.Score,
                in policy,
                activeRegenStacks: cand.Summary.ActiveRegenStacks,
                combatGeneratedPotionMask: cand.Summary.CombatGeneratedPotionMask,
                playerMaxHpOverflowed: false,
                currentExplicitPotionCount: candExplicitPotionCount,
                maxPotionUses: config.MaxPotionUses,
                maxOptionalPaidPotions: config.MaxOptionalPaidPotions,
                subtreeHazards: cand.Summary.SubtreeHazardFlags,
                nodeGrowthHpCredit: cand.Summary.GrowthHpCredit,
                nodeAlchemizeCount: cand.Summary.AlchemizeCount,
                nodeGrowthRewardCount: cand.Summary.GrowthRewardCount);
            ws.WaveDroppedPaidBound = HotTrackUpperBound.UnionOf(in ws.WaveDroppedPaidBound, in pBound);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsUShort(ReadOnlySpan<ushort> span, ushort value)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == value)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountFilledPotions(in CombatHotState state)
    {
        int filled = 0;
        int slots = Math.Min((int)state.PotionSlotCount, HotLimits.MaxPotions);
        for (int i = 0; i < slots; i++)
        {
            if (state.Potions[i] != 0)
                filled++;
        }
        return filled;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPileChoiceKind(HotChoiceKind kind)
        => kind is HotChoiceKind.HandCard or HotChoiceKind.DrawPile or HotChoiceKind.DiscardPile or HotChoiceKind.ExhaustPile;

    private static void StageCompletedTransition(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        HotColdSidecar? childCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        ReadOnlySpan<HotChoiceSelection> choices,
        int potionCostDelta,
        ushort potionSlotBit,
        byte optionalPaidCountDelta,
        byte explicitPotionDelta,
        byte ambergrisDelta)
    {
        if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
            && !policy.AllowsBrightestFlame(ws.WorkingState.BrightestFlameMaxHpSpent))
        {
            return;
        }

        byte autoPotionDelta = DetectAutoPotionDelta(in ws.ParentState, in ws.WorkingState, explicitPotionDelta);
        byte totalPotionDelta = (byte)(explicitPotionDelta + autoPotionDelta);

        HotSubtreeHazardFlags parentHazards = (HotSubtreeHazardFlags)parent.SubtreeHazardFlags;
        bool allowLazyInherit = false;
        if (policy.CanSubtreeBecomeBounded)
        {
            bool isTurnOrSetupBoundary = action.Kind == HotActionKind.EndTurn
                || ws.WorkingState.PlayerTurnNumber != ws.ParentState.PlayerTurnNumber
                || ((ws.ParentState.CombatFlags & HotCombatFlags.PendingTurnSetup) != 0
                    && (ws.WorkingState.CombatFlags & HotCombatFlags.PendingTurnSetup) == 0);
            bool hasActiveIncumbent = !config.DisableCertifiedIncumbentPruning
                && (frozenIncumbent.HasCertifiedZeroPotionBound || frozenIncumbent.HasCertifiedOverallBound);
            allowLazyInherit = CanLazyInheritSubtreeHazards(
                parentHazards,
                in ws.ParentState,
                in ws.WorkingState,
                action.Kind,
                isTurnOrSetupBoundary,
                hasChoices: choices.Length > 0,
                hasActiveIncumbent);
        }
        HotFastSummary summary = HotEvaluator.ExtractStage1(
            in ws.WorkingState, in policy, childCold, rules, parentHazards, allowLazyInherit);

        int nextExplicit = parent.ExplicitPotionCount + explicitPotionDelta;
        int nextOptionalPaid = parent.OptionalPaidPotionCount + optionalPaidCountDelta;
        int nextPotionCost = parent.PotionStrategicCost + potionCostDelta;

        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            nextPotionCost,
            nextOptionalPaid,
            in policy);

        ushort nextPotionMask = (ushort)(parent.PotionMask | potionSlotBit);
        if (!config.DisableCertifiedIncumbentPruning
            && HotEvaluator.IsPrunedByCertifiedIncumbent(
                in summary,
                nextOptionalPaid,
                nextExplicit,
                netPotionCostCenti,
                in frozenIncumbent,
                in policy,
                nextPotionMask,
                config.AllowPaidOptionalPotionsInContinuation,
                config.MaxPotionUses,
                config.MaxOptionalPaidPotions))
        {
            ws.WaveIncumbentPrunes++;
            return;
        }

        bool prePacked = false;
        int prePackedLen = 0;
        HotHash128 prePackedHash = default;
        if (!config.DisableCertifiedIncumbentPruning
            && ws.ForcedBoundCacheView != null
            && !policy.HasForcedDirectives
            && summary.Outcome == HotCombatOutcome.Ongoing
            && !summary.IsDefeat
            && !summary.IsEventDefeat)
        {
            int nextTotalPotions = parent.PotionCount + totalPotionDelta;
            if (TryCheckForcedEndTurnIncumbentPrune(
                    ws,
                    ref ws.WorkingState,
                    ref childCold,
                    rules,
                    in policy,
                    in config,
                    in frozenIncumbent,
                    nextPotionMask,
                    nextOptionalPaid,
                    nextExplicit,
                    nextTotalPotions,
                    netPotionCostCenti,
                    out prePacked,
                    out prePackedLen,
                    out prePackedHash))
            {
                ws.WaveIncumbentPrunes++;
                ws.WaveForcedEndTurnPrunes++;
                return;
            }
        }

        if (!ws.CanStageChild())
            return;

        long tPh = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotStateHandle stagedHandle;
        ReadOnlySpan<byte> packedSpan;
        HotHash128 hash;
        if (prePacked)
        {
            if (!ws.CanStagePackedState(prePackedLen))
                return;
            Span<byte> buf = ws.StagingArena.Reserve(prePackedLen);
            ws.ForcedEndTurnPackBuf!.AsSpan(0, prePackedLen).CopyTo(buf);
            stagedHandle = ws.StagingArena.CommitReserved(prePackedLen);
            packedSpan = ws.StagingArena.GetSpan(stagedHandle);
            hash = prePackedHash;
        }
        else
        {
            int packedSize = HotStatePacker.ComputePackedSize(in ws.WorkingState);
            if (!ws.CanStagePackedState(packedSize))
                return;
            Span<byte> buf = ws.StagingArena.Reserve(packedSize);
            int written = HotStatePacker.Pack(ref ws.WorkingState, ref childCold, buf, canonicalize: true);
            stagedHandle = ws.StagingArena.CommitReserved(written);
            packedSpan = ws.StagingArena.GetSpan(stagedHandle);
            hash = HotHash.ComputeHash(packedSpan, childCold);
        }
        ulong structHash = config.EnableStructuralDedup ? HotHash.ComputeStructuralHash(packedSpan, childCold) : 0UL;
        if (ws.MeasurePhasePerformance)
            ws.WavePackHashTicks += Stopwatch.GetTimestamp() - tPh;

        long tEv = ws.MeasurePhasePerformance ? Stopwatch.GetTimestamp() : 0;
        HotEvaluator.EvaluateState(
            in ws.WorkingState,
            childCold,
            rules,
            in policy,
            in evalLookup,
            in summary,
            netPotionCostCenti,
            parent.ActionCount + 1,
            config.EvalMode,
            out HotEvalFeatures eval,
            computeStructSigs: config.ComputeStructSigs,
            relaxRunEndingOngoingHp: config.RelaxRunEndingOngoingHp);
        if (ws.MeasurePhasePerformance)
            ws.WaveEvalTicks += Stopwatch.GetTimestamp() - tEv;

        int choiceOffset = choices.Length > 0 ? ws.AppendStagedChoices(choices) : -1;

        // Propagate mid-turn choice lookahead across remaining same-turn non-choice actions
        // (e.g. Headbutt(Bludgeon+) -> Strike) so tie-breaks stay lookahead-guided until EndTurn.
        bool inheritLookahead = choices.Length == 0
            && action.Kind != HotActionKind.EndTurn
            && action.Kind != HotActionKind.TurnSetup
            && parent.HasChoiceLookahead;

        bool tookExtraTurn = ws.WorkingState.PlayerTurnNumber > ws.ParentState.PlayerTurnNumber
            && ws.WorkingState.RoundNumber == ws.ParentState.RoundNumber;
        ws.AddStagedChild(new HotStagedChild
        {
            StagedHandle = stagedHandle,
            Cold = childCold,
            Hash = hash,
            StructuralHash = structHash,
            Summary = summary,
            Eval = eval,
            RolloutScore = inheritLookahead ? parent.RolloutScore : 0,
            ChoiceOffset = choiceOffset,
            Action = action,
            ChoiceCount = (byte)choices.Length,
            PotionCostDelta = potionCostDelta,
            PotionSlotBit = potionSlotBit,
            PotionCountDelta = totalPotionDelta,
            ExplicitPotionDelta = explicitPotionDelta,
            OptionalPaidCountDelta = optionalPaidCountDelta,
            AmbergrisDelta = ambergrisDelta,
            Flags = (inheritLookahead ? HotNodeFlags.HasChoiceLookahead : HotNodeFlags.None)
                | (tookExtraTurn ? HotNodeFlags.TookExtraTurn : HotNodeFlags.None),
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveChoiceBranchCap(HotChoiceKind kind, HotActionKind actionKind, in HotWaveExpansionConfig config)
    {
        int raw = kind == HotChoiceKind.HandCard
            ? config.MaxHandChoiceBranches
            : config.MaxPileChoiceBranches;
        if (actionKind == HotActionKind.TurnSetup)
        {
            int setupCap = raw > 0 ? raw : 64;
            return Math.Clamp(Math.Max(setupCap, 64), 64, HotExpansionWorkspace.TurnSetupChoiceResolvedCapacity);
        }
        return Math.Clamp(raw > 0 ? raw : 18, 1, 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCheckForcedEndTurnIncumbentPrune(
        HotExpansionWorkspace ws,
        ref CombatHotState workingState,
        ref HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        ushort nextPotionMask,
        int nextOptionalPaid,
        int nextExplicit,
        int nextTotalPotions,
        int netPotionCostCenti,
        out bool prePacked,
        out int prePackedLen,
        out HotHash128 prePackedHash)
    {
        prePacked = false;
        prePackedLen = 0;
        prePackedHash = default;

        HotForcedEndTurnBoundEngine.ResolveContinuationPaidPermissions(
            in workingState,
            nextPotionMask,
            nextOptionalPaid,
            in policy,
            config.AllowPaidOptionalPotionsInContinuation,
            config.MaxOptionalPaidPotions,
            out bool allowPaidCont,
            out bool allowPaidGeneratedCont);
        bool allowFreeCont = config.AllowZeroCostOptionalPotionsInContinuation;
        bool allowForcedCont = config.AllowForcedPotionsInContinuation;
        bool canUseMoreExplicit = config.MaxPotionUses < 0 || nextExplicit < config.MaxPotionUses;

        if (!HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                in workingState,
                cold,
                rules,
                in policy,
                allowPaidCont,
                allowFreeCont,
                allowForcedCont,
                canUseMoreExplicit,
                allowPaidGeneratedCont))
        {
            return false;
        }

        // Canonicalize & pack once into workspace buffer (0 B alloc; reused directly if node survives).
        byte[] packBuf = ws.ForcedEndTurnPackBuf!;
        int packedLen = HotStatePacker.Pack(ref workingState, ref cold, packBuf, canonicalize: true);
        ReadOnlySpan<byte> packedSpan = packBuf.AsSpan(0, packedLen);
        HotHash128 stateHash = HotHash.ComputeHash(packedSpan, cold);
        prePacked = true;
        prePackedLen = packedLen;
        prePackedHash = stateHash;

        HotForcedEndTurnTrackFlags flags = HotForcedEndTurnTrackFlags.None;
        if (allowPaidCont) flags |= HotForcedEndTurnTrackFlags.AllowPaidInContinuation;
        if (allowPaidGeneratedCont) flags |= HotForcedEndTurnTrackFlags.AllowPaidGeneratedInContinuation;
        if (allowFreeCont) flags |= HotForcedEndTurnTrackFlags.AllowFreeInContinuation;
        if (allowForcedCont) flags |= HotForcedEndTurnTrackFlags.AllowForcedInContinuation;
        if (canUseMoreExplicit) flags |= HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions;

        HotForcedEndTurnConstraintKey key = new(
            policyId: ws.ForcedBoundPolicyId,
            currentPotionMask: nextPotionMask,
            currentOptionalPaidCount: (byte)Math.Clamp(nextOptionalPaid, 0, byte.MaxValue),
            currentExplicitPotionCount: (byte)Math.Clamp(nextExplicit, 0, byte.MaxValue),
            currentPotionCount: (byte)Math.Clamp(nextTotalPotions, 0, byte.MaxValue),
            currentNetPotionCostCenti: netPotionCostCenti,
            trackFlags: flags);

        HotTrackUpperBound forcedBound;
        if (ws.ForcedBoundCacheView!.TryGet(in stateHash, packedSpan, cold, in key, out forcedBound)
            || ws.TryLookupLocalPendingForcedBound(in stateHash, packedSpan, cold, in key, out forcedBound))
        {
            ws.WaveForcedEndTurnCacheHits++;
        }
        else
        {
            ws.WaveForcedEndTurnCacheMisses++;
            forcedBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                in workingState,
                cold,
                rules,
                in policy,
                in key,
                ref ws.ForcedEndTurnBaseState,
                ref ws.ForcedEndTurnWorkState,
                ws.ForcedEndTurnScratch,
                ws.ForcedEndTurnOptBuf!,
                ws.ForcedEndTurnLayerA!,
                ws.ForcedEndTurnLayerB!);
            ws.TryRecordPendingForcedBound(in stateHash, packedSpan, cold, in key, in forcedBound);
        }

        return HotEvaluator.IsBoundPrunedByCertifiedIncumbent(
            in forcedBound,
            nextOptionalPaid,
            nextExplicit,
            in frozenIncumbent,
            in policy,
            allowPaidCont || allowPaidGeneratedCont);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasUnsatisfiedHardPotionConstraint(
        ushort potionMask,
        int explicitPotionCount,
        in HotSearchPolicy policy)
        => policy.HasHardPotionConstraint
            && ((potionMask & policy.ForcedPotionSlotMask) != policy.ForcedPotionSlotMask
                || (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
                    && explicitPotionCount < policy.MinimumRequiredPotionUses));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSurvivingOngoing(in HotFastSummary summary)
        => summary.Outcome == HotCombatOutcome.Ongoing && !summary.IsDefeat && !summary.IsEventDefeat;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHandCardSlyByUid(in CombatHotState state, ushort cardUid)
    {
        int handCount = state.HandCount;
        for (int i = 0; i < handCount; i++)
        {
            if (state.Cards[i].CardUid == cardUid)
            {
                return (state.Cards[i].LocalKeywordsMask & HotCardKeywordMask.Sly) != 0
                    || (state.Cards[i].Flags & HotCardFlags.IsSlyThisTurn) != 0;
            }
        }
        return false;
    }

    /// <summary>
    /// When a Depth-0 <see cref="HotActionKind.TurnSetup"/> choice tree truncates under an unsatisfied
    /// hard potion constraint and every resolved branch ended combat before <c>Play</c> phase,
    /// greedily probes one non-Sly / optional-skip continuation (0 B heap allocation) so a legal
    /// <c>Play</c>-phase branch with potion opportunity is not lost to screening or cap truncation.
    /// </summary>
    private static void TryProbeTurnSetupPlayContinuation(
        HotExpansionWorkspace ws,
        in HotSearchNode parent,
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotEvalLookup evalLookup,
        in HotWaveExpansionConfig config,
        in HotIncumbentBound frozenIncumbent,
        HotAction action,
        int resolvedCap,
        int nextExplicit,
        int nextOptionalPaid,
        int nextPotionCost,
        ushort nextPotionMask,
        ref int resolvedCount)
    {
        for (int i = 0; i < resolvedCount; i++)
        {
            if (IsSurvivingOngoing(in ws.ChoiceResolved[i].Summary))
                return;
        }

        HotChoicePrefix pfx = default;
        for (int step = 0; step <= HotLimits.MaxChoicesPerAction; step++)
        {
            CombatHotState.CopyLiveFrom(in replayBaseState, ref ws.WorkingState);
            HotColdSidecar? branchCold = replayBaseCold;
            ws.WaveChoiceBranches++;

            HotStepResult res;
            try
            {
                res = HotCombatEngine.Step(ref ws.WorkingState, ref branchCold, rules, ws.Scratch, action, pfx.AsSpan());
            }
            catch (HotCapacityExceededException)
            {
                return;
            }

            if (!res.Executed)
                return;

            if (!res.NeedsChoice)
            {
                bool isOngoingSurviving = ws.WorkingState.TerminalOutcome == HotCombatOutcome.Ongoing
                    && (ws.WorkingState.Player.Flags & HotCreatureFlags.Alive) != 0
                    && (ws.WorkingState.CombatFlags & (HotCombatFlags.IsAboutToLose | HotCombatFlags.BattlewornDummyTimedOut)) == 0;
                if (!isOngoingSurviving)
                    return;

                bool evicted = false;
                HotResolvedChoice saved = default;
                if (resolvedCount >= resolvedCap && resolvedCap > 0)
                {
                    saved = ws.ChoiceResolved[resolvedCount - 1];
                    ws.ChoiceResolved[resolvedCount - 1].Cold = null;
                    resolvedCount--;
                    evicted = true;
                }

                int before = resolvedCount;
                ws.WaveTransitions++;
                TryRecordResolvedChoice(
                    ws,
                    in parent,
                    branchCold,
                    rules,
                    in policy,
                    in evalLookup,
                    in config,
                    in frozenIncumbent,
                    action.Kind,
                    in pfx,
                    resolvedCap,
                    nextExplicit,
                    nextOptionalPaid,
                    nextPotionCost,
                    nextPotionMask,
                    ref resolvedCount);

                if (evicted && resolvedCount == before)
                    ws.ChoiceResolved[resolvedCount++] = saved;
                return;
            }

            if (pfx.Count >= HotLimits.MaxChoicesPerAction)
                return;

            int subCount;
            try
            {
                subCount = HotCombatEngine.EnumerateChoiceOptions(
                    in ws.WorkingState,
                    branchCold,
                    rules,
                    ws.Scratch,
                    ws.ChoiceSubOptBuf,
                    policy.NeverPlayCardDefIds);
            }
            catch (HotCapacityExceededException)
            {
                return;
            }

            if (subCount <= 0)
                return;

            HotChoiceSelection chosen;
            if (ws.Scratch.PendingChoiceMin == 0)
            {
                chosen = new HotChoiceSelection(HotChoiceKind.None, 0, 0);
            }
            else if (ws.Scratch.PendingChoiceKind == HotChoiceKind.HandCard)
            {
                int bestIdx = -1;
                int bestPriority = -1; // 2 = non-Sly, 1 = non-Attack Sly, 0 = any non-None
                for (int i = 0; i < subCount; i++)
                {
                    HotChoiceSelection opt = ws.ChoiceSubOptBuf[i];
                    if (opt.Kind == HotChoiceKind.None)
                        continue;
                    int priority;
                    if (!IsHandCardSlyByUid(in ws.WorkingState, opt.CardUidOrIndex))
                        priority = 2;
                    else if (opt.CardDefId < rules.Cards.Length && rules.Cards[opt.CardDefId].Type != CardType.Attack)
                        priority = 1;
                    else
                        priority = 0;

                    if (priority > bestPriority)
                    {
                        bestPriority = priority;
                        bestIdx = i;
                        if (priority == 2)
                            break;
                    }
                }
                chosen = bestIdx >= 0 ? ws.ChoiceSubOptBuf[bestIdx] : ws.ChoiceSubOptBuf[0];
            }
            else
            {
                chosen = ws.ChoiceSubOptBuf[0];
                for (int i = 0; i < subCount; i++)
                {
                    if (ws.ChoiceSubOptBuf[i].Kind != HotChoiceKind.None)
                    {
                        chosen = ws.ChoiceSubOptBuf[i];
                        break;
                    }
                }
            }

            pfx.Selections[pfx.Count++] = chosen;
        }
    }

    /// <summary>
    /// Guarantees that a truncated <see cref="HotActionKind.TurnSetup"/> choice selection retains at
    /// least one surviving ongoing continuation (preferring a same-turn <c>Play</c>-phase branch) when
    /// an unsatisfied hard potion constraint is active and such a branch exists in <paramref name="resolved"/>.
    /// </summary>
    private static void EnsureTurnSetupPlayContinuationSelected(
        HotResolvedChoice[] resolved,
        int resolvedCount,
        int parentTurn,
        int cap,
        Span<int> selectedIndices,
        ref int selectedCount)
    {
        for (int i = 0; i < selectedCount; i++)
        {
            if (IsSurvivingOngoing(in resolved[selectedIndices[i]].Summary))
                return;
        }

        int bestIdx = -1;
        bool bestSameTurn = false;
        long bestScore = long.MinValue;
        int bestHpLost = int.MaxValue;

        for (int i = 0; i < resolvedCount; i++)
        {
            ref readonly HotResolvedChoice c = ref resolved[i];
            if (!IsSurvivingOngoing(in c.Summary))
                continue;

            bool sameTurn = c.Summary.Turn == parentTurn;
            if (bestIdx < 0
                || (sameTurn && !bestSameTurn)
                || (sameTurn == bestSameTurn
                    && (c.Eval.Score > bestScore
                        || (c.Eval.Score == bestScore && c.Summary.HpLost < bestHpLost))))
            {
                bestIdx = i;
                bestSameTurn = sameTurn;
                bestScore = c.Eval.Score;
                bestHpLost = c.Summary.HpLost;
            }
        }

        if (bestIdx < 0)
            return;

        if (selectedCount < cap)
            selectedIndices[selectedCount++] = bestIdx;
        else if (selectedCount > 0)
            selectedIndices[selectedCount - 1] = bestIdx;
    }

    internal static byte DetectAutoPotionDelta(
        in CombatHotState before,
        in CombatHotState after,
        byte explicitPotionDelta)
    {
        int beforeFilled = CountFilledPotions(in before);
        int afterFilled = CountFilledPotions(in after);
        int totalConsumed = Math.Max(0, beforeFilled - afterFilled);
        int auto = totalConsumed - explicitPotionDelta;
        return auto > 0 ? (byte)auto : (byte)0;
    }

    private static ulong ComputeDuplicateHandMask(in CombatHotState s, HotColdSidecar? cold)
    {
        int handCount = Math.Min((int)s.HandCount, 64);
        if (handCount <= 1)
            return 0UL;

        ulong dupMask = 0UL;
        bool hasAnyUidRef = HotCombatEngine.HasAnyCardUidReference(in s, cold);

        for (int j = 1; j < handCount; j++)
        {
            ref readonly HotCard cj = ref s.Cards[j];
            if (hasAnyUidRef && cj.CardUid != 0 && HotCombatEngine.IsCardUidReferenced(in s, cold, cj.CardUid))
                continue;

            ReadOnlySpan<byte> bytesJ = HotStatePacker.AsReadOnlyBytes(in cj);
            for (int i = 0; i < j; i++)
            {
                if ((dupMask & (1UL << i)) != 0)
                    continue;
                ref readonly HotCard ci = ref s.Cards[i];
                if (ci.CardDefId != cj.CardDefId)
                    continue;
                if (hasAnyUidRef && ci.CardUid != 0 && HotCombatEngine.IsCardUidReferenced(in s, cold, ci.CardUid))
                    continue;

                ReadOnlySpan<byte> bytesI = HotStatePacker.AsReadOnlyBytes(in ci);
                if (bytesI[4..].SequenceEqual(bytesJ[4..]))
                {
                    dupMask |= 1UL << j;
                    break;
                }
            }
        }

        return dupMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AssignDeterministicCardUids(ref CombatHotState s)
    {
        int total = s.TotalCardCount;
        ushort next = s.NextCardUid;
        if (next == 0)
            next = 1;
        for (int i = 0; i < total; i++)
        {
            if (s.Cards[i].CardUid == 0)
                s.Cards[i].CardUid = next++;
        }
        s.NextCardUid = next;
    }

    internal void PrepareBatch(int parentCount)
    {
        int workers = _maxWorkers == 1 || parentCount <= 2 ? 1 : Math.Min(_maxWorkers, parentCount);
        for (int w = 0; w < workers; w++)
            _workspaces[w].ResetWave();
        PrepareBatch(parentCount, workers);
        // A two-parent batch uses the single-worker path regardless of DOP.
        _workspaces[0].PrepareParents(2);
    }

    private void PrepareBatch(int count, int workers)
    {
        for (int w = 0; w < workers; w++)
            _workspaces[w].PrepareParents((count + workers - 1 - w) / workers);
    }

    private void SetJob(
        HotNodeArena nodes, PackedStateArena states, HotRules rules, in HotSearchPolicy policy,
        in HotEvalLookup lookup, int count, int workers, CancellationToken cancellation,
        bool relaxRunEndingOngoingHp = false)
    {
        _jobNodes = nodes;
        _jobStates = states;
        _jobRules = rules;
        _jobPolicy = policy;
        _jobLookup = lookup;
        _jobCount = count;
        _jobWorkers = workers;
        _nextJobIndex = 0;
        _jobCancellation = cancellation;
        bool omitForSearch = OmitMonsterLogOverflow && rules.CanOmitMonsterLogOverflow;
        bool omitForProbe = rules.CanOmitMonsterLogOverflow;
        if (_sharedProbeCache != null && !ReferenceEquals(_sharedProbeCacheRules, rules))
        {
            Array.Clear(_sharedProbeCache);
            _sharedProbeCacheRules = rules;
        }
        ulong policyFp = policy.ComputeEvalCacheFingerprint(relaxRunEndingOngoingHp);
        for (int w = 0; w < workers; w++)
        {
            _workspaces[w].Scratch.OmitMonsterLogOverflow = omitForSearch;
            _workspaces[w].ChoiceProbeScratch.OmitMonsterLogOverflow = omitForProbe;
            _workspaces[w].ForcedEndTurnScratch.OmitMonsterLogOverflow = omitForSearch;
            _workspaces[w].SharedProbeCacheView = _sharedProbeCache;
            _workspaces[w].PolicyFingerprint = policyFp;
            _workspaces[w].MeasurePhasePerformance = MeasurePhasePerformance;
        }
    }

    private void ExpandWorker(int index)
    {
        HotExpansionWorkspace ws = _workspaces[index];
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        while (!_jobCancellation.IsCancellationRequested)
        {
            int p = Interlocked.Increment(ref _nextJobIndex) - 1;
            if (p >= _jobCount)
                break;
            _parentOwner[p] = index;
            _parentSliceStart[p] = ws.StagedChildCount;
            _parentProbeStart[p] = ws.PendingProbeCount;
            _parentForcedBoundStart[p] = ws.PendingForcedBoundCount;
            ws.BeginParent();
            ExpandSingleParent(ws, _jobParents[p], _jobNodes, _jobStates, _jobRules,
                in _jobPolicy, in _jobLookup, _jobPotionCosts, in _jobConfig, in _jobIncumbent);
            _parentSliceCount[p] = ws.StagedChildCount - _parentSliceStart[p];
            _parentProbeCount[p] = ws.PendingProbeCount - _parentProbeStart[p];
            _parentForcedBoundCount[p] = ws.PendingForcedBoundCount - _parentForcedBoundStart[p];
        }
        ws.WaveAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }

    private void StandPatWorker(int index)
    {
        HotExpansionWorkspace ws = _workspaces[index];
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        while (!_jobCancellation.IsCancellationRequested)
        {
            int p = Interlocked.Increment(ref _nextJobIndex) - 1;
            if (p >= _jobCount)
                break;
            _standPatOwnerWs[p] = index;
            _standPatExecuted[p] = RunSingleStandPat(ws, _standPatMissNodeIds[p], _jobNodes,
                _jobStates, _jobRules, in _jobPolicy, in _jobLookup, _jobEvalMode, _jobEnableStructuralDedup, _jobComputeStructSigs, _jobRelaxRunEndingOngoingHp, out _standPatResults[p]);
        }
        ws.WaveAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }

    private void EnsureParentMapCapacity(int required)
    {
        if (required <= _parentMapCapacity)
            return;
        int next = _parentMapCapacity;
        while (next < required)
            next <<= 1;
        _jobParents = new int[next];
        _parentOwner = new int[next];
        _parentSliceStart = new int[next];
        _parentSliceCount = new int[next];
        _parentProbeStart = new int[next];
        _parentProbeCount = new int[next];
        _parentForcedBoundStart = new int[next];
        _parentForcedBoundCount = new int[next];
        _parentMapCapacity = next;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Workers.Dispose();
        _forcedEndTurnCache?.Dispose();
        for (int i = 0; i < _workspaces.Length; i++)
            _workspaces[i].Dispose();
    }
}

/// <summary>Synchronous, reusable dispatch for bounded search batches.</summary>
internal sealed class HotSearchWorkers : IDisposable
{
    private readonly object _gate = new();
    private readonly Task[] _workers;
    private Action<int>? _work;
    private int _generation;
    private int _workerCount;
    private int _remaining;
    private int _failedWorkers;
    private bool _disposed;

    public HotSearchWorkers(int dop)
    {
        _workers = new Task[dop - 1];
        for (int i = 0; i < _workers.Length; i++)
        {
            int worker = i + 1;
            _workers[i] = Task.Factory.StartNew(() => Work(worker), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    public void Run(int workerCount, Action<int> work)
    {
        if (workerCount == 1)
        {
            work(0);
            return;
        }

        lock (_gate)
        {
            _work = work;
            _workerCount = workerCount;
            _remaining = workerCount - 1;
            _generation++;
            Monitor.PulseAll(_gate);
        }

        try
        {
            work(0);
        }
        finally
        {
            lock (_gate)
            {
                while (_remaining != 0)
                    Monitor.Wait(_gate);
                _work = null;
            }
        }
        if (_failedWorkers != 0)
            _workers[System.Numerics.BitOperations.TrailingZeroCount(_failedWorkers)].GetAwaiter().GetResult();
    }

    private void Work(int index)
    {
        HotCombatEngine.WarmWorkerThreadStatics();
        int generation = 0;
        while (true)
        {
            Action<int> work;
            lock (_gate)
            {
                while (!_disposed && (generation == _generation || index >= _workerCount))
                    Monitor.Wait(_gate);
                if (_disposed)
                    return;
                generation = _generation;
                work = _work!;
            }

            bool completed = false;
            try
            {
                work(index);
                completed = true;
            }
            finally
            {
                lock (_gate)
                {
                    if (!completed)
                        _failedWorkers |= 1 << (index - 1);
                    if (--_remaining == 0)
                        Monitor.PulseAll(_gate);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Monitor.PulseAll(_gate);
        }
        for (int i = 0; i < _workers.Length; i++)
        {
            if ((_failedWorkers & (1 << i)) == 0)
                _workers[i].GetAwaiter().GetResult();
        }
    }
}
