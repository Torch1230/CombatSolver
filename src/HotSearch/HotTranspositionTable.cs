using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using CombatSolver.HotKernel;

namespace CombatSolver.HotSearch;

internal enum HotTtResult : byte
{
    Admitted = 0,
    Dominated = 1,
    BypassedLimit = 2,
    DominatedFingerprintOnly = 3,
}

internal enum HotTtPreProbeResult : byte
{
    Miss = 0,
    Dominated = 1,
    NeedsScore = 2,
    DominatedFingerprintOnly = 3,
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotTtEntry
{
    public HotHash128 Hash;       // 16 B
    public uint Generation;       // 4 B
    public int FirstLabelIdx;     // 4 B (-1 when empty)
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotTtLabel
{
    public HotStateHandle StateHandle;
    public int NodeId;
    public HotColdSidecar? Cold;
    public HotTtQuality Quality;
    public int NextLabelIdx;
    public ushort PackedLength;
    public bool Active;
}

internal readonly record struct HotTtProbeData(HotHash128 Hash, HotTtQuality Quality);

internal readonly record struct HotTtQuality(
    long Score,
    int HpLost,
    int PotionStrategicCost,
    int PotionInventoryCreditHp,
    short DeathSaveHpRestored,
    ushort ActionCount,
    ushort ForcedPotionMask,
    ushort AlchemizeCount,
    byte PotionCount,
    byte DeathSaveUseCount,
    byte OptionalPaidPotionCount,
    byte ExplicitPotionProgress,
    byte RemainingPotionUses,
    byte RemainingTurnActions)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Dominates(in HotTtQuality other)
        => DominatesWithoutScore(in other)
            && Score >= other.Score;

    /// <summary>
    /// Sound score-independent dominance check for identical ongoing states within the same search pass.
    /// Since <see cref="HotEvaluator.EvaluateState"/> depends externally only on <c>netPotionCostCenti</c>
    /// (monotone in <see cref="OptionalPaidPotionCount"/> / <see cref="PotionStrategicCost"/>) and
    /// <c>-ActionCount * 5</c>, dominating on all non-score dimensions guarantees <c>Score &gt;= other.Score</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool DominatesWithoutScore(in HotTtQuality other)
        => (ForcedPotionMask & other.ForcedPotionMask) == other.ForcedPotionMask
            && ExplicitPotionProgress == other.ExplicitPotionProgress
            && RemainingPotionUses >= other.RemainingPotionUses
            && RemainingTurnActions >= other.RemainingTurnActions
            && ActionCount <= other.ActionCount
            && PotionCount <= other.PotionCount
            && OptionalPaidPotionCount <= other.OptionalPaidPotionCount
            && PotionInventoryCreditHp >= other.PotionInventoryCreditHp
            && PotionStrategicCost <= other.PotionStrategicCost
            && AlchemizeCount >= other.AlchemizeCount
            && DeathSaveUseCount <= other.DeathSaveUseCount
            && DeathSaveHpRestored <= other.DeathSaveHpRestored
            && HpLost <= other.HpLost;
}

/// <summary>
/// Open-addressed power-of-2 transposition table with epoch-based O(1) pass reset,
/// intrusive pooled label slab (zero per-collision <c>List&lt;T&gt;</c> allocations),
/// lock-free read-only pre-eval worker probing, deferred mid-turn staging support,
/// exact <see cref="HotHash.PackedEquals"/> verification on hash matches, and multi-objective
/// Pareto dominance using <see cref="HotTtQuality"/>.
/// </summary>
internal sealed class HotTranspositionTable : IDisposable
{
    private const int DefaultInitialCapacity = 16_384; // power of 2
    private const int DefaultInitialLabelCapacity = 32_768;
    private const int MaxLabelsPerHashKey = 8;

    private HotTtEntry[] _entries;
    private HotTtLabel[] _labels;
    private int _mask;
    private int _activeEntries;
    private int _labelCount;
    private uint _generation;
    private int _tableVersion;
    private HotHash128 _lastCheckHash;
    private int _lastCheckSlot = -1;
    private int _lastCheckVersion = -1;
    private readonly int _entryLimit;
    private bool _disposed;

    public HotTranspositionTable(int entryLimit = SearchPolicySnapshot.DefaultTranspositionEntryLimit)
    {
        _entryLimit = entryLimit;
        _entries = RentZeroedEntries(DefaultInitialCapacity);
        _mask = DefaultInitialCapacity - 1;
        _labels = ArrayPool<HotTtLabel>.Shared.Rent(DefaultInitialLabelCapacity);
        _generation = 1;
    }

    internal void PrepareBatch(int entries)
    {
        int required = _activeEntries + entries;
        if (_entryLimit > 0)
            required = Math.Min(required, _entryLimit);
        while ((long)required * 8 >= (long)(_mask + 1) * 5)
            GrowTable();
        while (_labelCount + entries > _labels.Length)
            GrowLabels();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe void PrefetchSlot(ulong hashLo)
    {
        if (Sse.IsSupported)
        {
            int slot = (int)(hashLo & (ulong)_mask);
            fixed (HotTtEntry* p = &_entries[slot])
                Sse.Prefetch0(p);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe void PrefetchLabelIfPresent(in HotHash128 hash)
    {
        if (Sse.IsSupported)
        {
            int slot = (int)(hash.Lo & (ulong)_mask);
            ref readonly HotTtEntry entry = ref _entries[slot];
            if (entry.Generation == _generation && entry.Hash == hash)
            {
                int labelIdx = entry.FirstLabelIdx;
                if ((uint)labelIdx < (uint)_labels.Length)
                {
                    fixed (int* lp = &_labels[labelIdx].NodeId)
                        Sse.Prefetch0(lp);
                }
            }
        }
    }

    public int ActiveEntryCount => _activeEntries;
    public int LabelCount => _labelCount;
    public int DominatedPrunes { get; private set; }
    public int FingerprintOnlyDominatedPrunes { get; private set; }
    public int LimitBypasses { get; private set; }
    public int HashCollisionGuards { get; private set; }

    internal void RecordPreEvalDominatedPrunes(int totalCount, int fpCount)
    {
        DominatedPrunes += totalCount;
        FingerprintOnlyDominatedPrunes += fpCount;
    }

    /// <summary>
    /// Thread-safe, strictly read-only pre-evaluation dominance probe against committed TT entries
    /// from prior waves/batches. Never mutates table state or counters.
    /// </summary>
    public HotTtPreProbeResult ProbePreEvalReadOnly(
        in HotHash128 hash,
        in HotTtQuality preQuality,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena)
    {
        HotTtEntry[] entries = _entries;
        HotTtLabel[] labels = _labels;
        int mask = _mask;
        uint gen = _generation;
        int slot = (int)(hash.Lo & (ulong)mask);

        while (true)
        {
            ref readonly HotTtEntry entry = ref entries[slot];
            if (entry.Generation != gen)
                return HotTtPreProbeResult.Miss;

            if (entry.Hash == hash)
            {
                int labelIdx = entry.FirstLabelIdx;
                while (labelIdx >= 0)
                {
                    ref readonly HotTtLabel existing = ref labels[labelIdx];
                    if (existing.Active && existing.Quality.DominatesWithoutScore(in preQuality))
                    {
                        if (LabelMatchesState(in existing, candidatePacked, candidateCold, mainArena, out bool fingerprintOnly))
                        {
                            return fingerprintOnly
                                ? HotTtPreProbeResult.DominatedFingerprintOnly
                                : HotTtPreProbeResult.Dominated;
                        }
                    }
                    labelIdx = existing.NextLabelIdx;
                }
                return HotTtPreProbeResult.NeedsScore;
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>
    /// O(1) reset between search passes by bumping the generation counter (zero allocation, zero GC).
    /// </summary>
    public void ResetForNextPass()
    {
        if (_disposed)
            return;

        if (_labelCount > 0)
            Array.Clear(_labels, 0, Math.Min(_labelCount, _labels.Length));

        _generation++;
        if (_generation == 0)
        {
            Array.Clear(_entries, 0, _entries.Length);
            _generation = 1;
        }

        _activeEntries = 0;
        _labelCount = 0;
        _tableVersion++;
        _lastCheckSlot = -1;
        _lastCheckVersion = -1;
    }

    /// <summary>
    /// Updates active TT label handles after a mid-turn packed-state compaction.
    /// </summary>
    public void RelocateHandles(HotNodeArena nodeArena)
    {
        if (_disposed || _labelCount == 0)
            return;

        HotTtLabel[] labels = _labels;
        int count = _labelCount;
        for (int i = 0; i < count; i++)
        {
            ref HotTtLabel label = ref labels[i];
            if (!label.Active)
                continue;

            int nodeId = label.NodeId;
            if (nodeId >= 0)
            {
                HotStateHandle relocated = nodeArena.GetRef(nodeId).StateHandle;
                label.StateHandle = relocated;
                if (relocated.Length == 0)
                    label.NodeId = -1;
            }
            else if (nodeId == -1)
            {
                label.StateHandle = default;
            }
        }

        _lastCheckSlot = -1;
        _lastCheckVersion = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LabelMatchesState(
        in HotTtLabel existing,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena,
        out bool fingerprintOnly)
    {
        if (existing.StateHandle.Length > 0)
        {
            fingerprintOnly = false;
            return HotHash.PackedEquals(
                candidatePacked,
                candidateCold,
                mainArena.GetSpan(existing.StateHandle),
                existing.Cold);
        }

        fingerprintOnly = true;
        return existing.PackedLength != 0
            && existing.PackedLength == candidatePacked.Length
            && HotColdSidecar.StructuralEquals(candidateCold, existing.Cold);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LabelMatchesStateOrStaged(
        in HotTtLabel existing,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[]? workspaces,
        out bool fingerprintOnly)
    {
        if (existing.NodeId <= -2 && workspaces != null)
        {
            fingerprintOnly = false;
            return HotHash.PackedEquals(
                candidatePacked,
                candidateCold,
                workspaces[-existing.NodeId - 2].StagingArena.GetSpan(existing.StateHandle),
                existing.Cold);
        }

        return LabelMatchesState(in existing, candidatePacked, candidateCold, mainArena, out fingerprintOnly);
    }

    /// <summary>
    /// Checks whether <paramref name="probe"/> is dominated by an existing identical state in the table.
    /// Does NOT mutate the table; safe to call before committing packed bytes to the main arena.
    /// </summary>
    public HotTtResult CheckDominance(
        in HotTtProbeData probe,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena,
        out int resolvedSlot)
        => CheckDominanceCore(in probe, candidatePacked, candidateCold, mainArena, workspaces: null, out resolvedSlot);

    internal HotTtResult CheckDominanceOrStaged(
        in HotTtProbeData probe,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[] workspaces,
        out int resolvedSlot)
        => CheckDominanceCore(in probe, candidatePacked, candidateCold, mainArena, workspaces, out resolvedSlot);

    private HotTtResult CheckDominanceCore(
        in HotTtProbeData probe,
        ReadOnlySpan<byte> candidatePacked,
        HotColdSidecar? candidateCold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[]? workspaces,
        out int resolvedSlot)
    {
        HotTtEntry[] entries = _entries;
        HotTtQuality quality = probe.Quality;
        int mask = _mask;
        uint gen = _generation;
        int slot = (int)(probe.Hash.Lo & (ulong)mask);

        while (true)
        {
            ref readonly HotTtEntry entry = ref entries[slot];
            if (entry.Generation != gen)
            {
                _lastCheckHash = probe.Hash;
                _lastCheckSlot = slot;
                _lastCheckVersion = _tableVersion;
                resolvedSlot = slot;
                return _entryLimit > 0 && _activeEntries >= _entryLimit
                    ? HotTtResult.BypassedLimit
                    : HotTtResult.Admitted;
            }

            if (entry.Hash == probe.Hash)
            {
                int labelIdx = entry.FirstLabelIdx;
                while (labelIdx >= 0)
                {
                    ref readonly HotTtLabel existing = ref _labels[labelIdx];
                    if (existing.Active && existing.Quality.Dominates(in quality))
                    {
                        if (LabelMatchesStateOrStaged(in existing, candidatePacked, candidateCold, mainArena, workspaces, out bool fingerprintOnly))
                        {
                            DominatedPrunes++;
                            if (fingerprintOnly)
                                FingerprintOnlyDominatedPrunes++;
                            resolvedSlot = slot;
                            return fingerprintOnly ? HotTtResult.DominatedFingerprintOnly : HotTtResult.Dominated;
                        }
                        HashCollisionGuards++;
                    }
                    labelIdx = existing.NextLabelIdx;
                }

                resolvedSlot = slot;
                return HotTtResult.Admitted;
            }

            slot = (slot + 1) & mask;
        }
    }

    public void InsertAdmitted(
        in HotTtProbeData probe,
        HotStateHandle committedHandle,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        int resolvedSlot,
        int nodeId = -1,
        bool skipDominanceRecheck = false)
        => _ = InsertAdmittedInternal(in probe, committedHandle, cold, mainArena, workspaces: null, resolvedSlot, nodeId, skipDominanceRecheck);

    public void InsertAdmitted(
        in HotTtProbeData probe,
        HotStateHandle committedHandle,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        int nodeId = -1)
        => _ = InsertAdmittedSlow(in probe, committedHandle, cold, mainArena, workspaces: null, nodeId);

    /// <summary>
    /// Inserts an admitted state during a deferred mid-turn wave (either an immediately packed
    /// end-turn child with <c>nodeId &gt;= 0</c>, or a deferred mid-turn child whose packed bytes
    /// temporarily reside in <c>workspaces[wsIdx].StagingArena</c> with <c>nodeId = -(wsIdx + 2)</c>).
    /// Returns the allocated/overwritten label index (or <c>-1</c> if capped or limit-bypassed).
    /// </summary>
    internal int InsertAdmittedWithDeferredSupport(
        in HotTtProbeData probe,
        HotStateHandle handle,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[] workspaces,
        int resolvedSlot,
        int nodeId,
        bool skipDominanceRecheck)
        => InsertAdmittedInternal(in probe, handle, cold, mainArena, workspaces, resolvedSlot, nodeId, skipDominanceRecheck);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BindDeferredLabel(int labelIdx, int wsIdx, HotStateHandle expectedStagedHandle, HotStateHandle committedHandle, int nodeId)
    {
        ref HotTtLabel label = ref _labels[labelIdx];
        if (label.Active && label.NodeId == -(wsIdx + 2) && label.StateHandle == expectedStagedHandle)
        {
            label.StateHandle = committedHandle;
            label.NodeId = nodeId;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DemoteDeferredLabelToFingerprint(int labelIdx, int wsIdx, HotStateHandle expectedStagedHandle)
    {
        ref HotTtLabel label = ref _labels[labelIdx];
        if (label.Active && label.NodeId == -(wsIdx + 2) && label.StateHandle == expectedStagedHandle)
        {
            label.StateHandle = default;
            label.NodeId = -1;
        }
    }

    private int InsertAdmittedInternal(
        in HotTtProbeData probe,
        HotStateHandle handle,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[]? workspaces,
        int resolvedSlot,
        int nodeId,
        bool skipDominanceRecheck)
    {
        HotTtEntry[] entries = _entries;
        uint gen = _generation;

        if ((uint)resolvedSlot < (uint)entries.Length)
        {
            ref HotTtEntry entry = ref entries[resolvedSlot];
            if (entry.Generation == gen && entry.Hash == probe.Hash)
            {
                return AttachLabelToEntry(resolvedSlot, in probe, handle, nodeId, cold, mainArena, workspaces, skipDominanceRecheck);
            }

            if (entry.Generation != gen)
            {
                bool slotProvenEmptyForHash = resolvedSlot == (int)(probe.Hash.Lo & (ulong)_mask)
                    || (_lastCheckVersion == _tableVersion
                        && _lastCheckSlot == resolvedSlot
                        && _lastCheckHash == probe.Hash);

                if (slotProvenEmptyForHash)
                {
                    if (_entryLimit > 0 && _activeEntries >= _entryLimit)
                    {
                        LimitBypasses++;
                        return -1;
                    }

                    if ((_activeEntries + 1) * 8 < (_mask + 1) * 5)
                    {
                        int newLabelIdx = AllocateLabel(in probe, handle, nodeId, cold, nextLabelIdx: -1);
                        entry.Hash = probe.Hash;
                        entry.Generation = gen;
                        entry.FirstLabelIdx = newLabelIdx;
                        _activeEntries++;
                        return newLabelIdx;
                    }
                }
            }
        }

        return InsertAdmittedSlow(in probe, handle, cold, mainArena, workspaces, nodeId);
    }

    private int InsertAdmittedSlow(
        in HotTtProbeData probe,
        HotStateHandle handle,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[]? workspaces,
        int nodeId)
    {
        if (_entryLimit > 0 && _activeEntries >= _entryLimit)
        {
            if (!TryFindExistingSlot(probe.Hash, out int existingSlot))
            {
                LimitBypasses++;
                return -1;
            }
            return AttachLabelToEntry(existingSlot, in probe, handle, nodeId, cold, mainArena, workspaces, skipDominanceRecheck: false);
        }

        if ((_activeEntries + 1) * 8 >= (_mask + 1) * 5)
            GrowTable();

        HotTtEntry[] entries = _entries;
        int mask = _mask;
        uint gen = _generation;
        int slot = (int)(probe.Hash.Lo & (ulong)mask);

        while (true)
        {
            ref HotTtEntry entry = ref entries[slot];
            if (entry.Generation != gen)
            {
                int newLabelIdx = AllocateLabel(in probe, handle, nodeId, cold, nextLabelIdx: -1);
                entry.Hash = probe.Hash;
                entry.Generation = gen;
                entry.FirstLabelIdx = newLabelIdx;
                _activeEntries++;
                return newLabelIdx;
            }

            if (entry.Hash == probe.Hash)
            {
                return AttachLabelToEntry(slot, in probe, handle, nodeId, cold, mainArena, workspaces, skipDominanceRecheck: false);
            }

            slot = (slot + 1) & mask;
        }
    }

    private int AttachLabelToEntry(
        int slot,
        in HotTtProbeData probe,
        HotStateHandle handle,
        int nodeId,
        HotColdSidecar? cold,
        PackedStateArena mainArena,
        HotExpansionWorkspace[]? workspaces,
        bool skipDominanceRecheck)
    {
        ReadOnlySpan<byte> committedSpan = nodeId <= -2 && workspaces != null
            ? workspaces[-nodeId - 2].StagingArena.GetSpan(handle)
            : mainArena.GetSpan(handle);
        ref HotTtEntry entry = ref _entries[slot];
        HotTtQuality quality = probe.Quality;

        if (!skipDominanceRecheck)
        {
            int checkIdx = entry.FirstLabelIdx;
            while (checkIdx >= 0)
            {
                ref readonly HotTtLabel existing = ref _labels[checkIdx];
                if (existing.Active && existing.Quality.Dominates(in quality))
                {
                    if (LabelMatchesStateOrStaged(in existing, committedSpan, cold, mainArena, workspaces, out bool fingerprintOnly))
                    {
                        DominatedPrunes++;
                        if (fingerprintOnly)
                            FingerprintOnlyDominatedPrunes++;
                        return -1;
                    }
                    HashCollisionGuards++;
                }
                checkIdx = existing.NextLabelIdx;
            }
        }

        int activeCount = 0;
        int reusableIdx = -1;

        int labelIdx = entry.FirstLabelIdx;
        while (labelIdx >= 0)
        {
            ref HotTtLabel existing = ref _labels[labelIdx];
            if (!existing.Active)
            {
                if (reusableIdx < 0 && existing.NodeId == -1)
                    reusableIdx = labelIdx;
                labelIdx = existing.NextLabelIdx;
                continue;
            }

            if (quality.Dominates(in existing.Quality) && quality != existing.Quality
                && LabelMatchesStateOrStaged(in existing, committedSpan, cold, mainArena, workspaces, out _))
            {
                bool wasIntraWaveDeferred = existing.NodeId <= -2;
                existing.Active = false;
                existing.Cold = null;
                existing.StateHandle = default;
                existing.NodeId = wasIntraWaveDeferred ? int.MinValue : -1;
                if (!wasIntraWaveDeferred && reusableIdx < 0)
                    reusableIdx = labelIdx;
            }
            else
            {
                activeCount++;
            }

            labelIdx = existing.NextLabelIdx;
        }

        if (reusableIdx >= 0)
        {
            OverwriteLabel(reusableIdx, in probe, handle, nodeId, cold);
            return reusableIdx;
        }

        if (activeCount >= MaxLabelsPerHashKey)
            return -1;

        int newIdx = AllocateLabel(in probe, handle, nodeId, cold, entry.FirstLabelIdx);
        entry.FirstLabelIdx = newIdx;
        return newIdx;
    }

    private bool TryFindExistingSlot(HotHash128 hash, out int foundSlot)
    {
        HotTtEntry[] entries = _entries;
        int mask = _mask;
        uint gen = _generation;
        int slot = (int)(hash.Lo & (ulong)mask);

        while (true)
        {
            ref readonly HotTtEntry entry = ref entries[slot];
            if (entry.Generation != gen)
            {
                foundSlot = -1;
                return false;
            }
            if (entry.Hash == hash)
            {
                foundSlot = slot;
                return true;
            }
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OverwriteLabel(int index, in HotTtProbeData probe, HotStateHandle handle, int nodeId, HotColdSidecar? cold)
        => _labels[index] = CreateLabel(in probe, handle, nodeId, cold, _labels[index].NextLabelIdx);

    private int AllocateLabel(in HotTtProbeData probe, HotStateHandle handle, int nodeId, HotColdSidecar? cold, int nextLabelIdx)
    {
        if (_labelCount >= _labels.Length)
            GrowLabels();

        int index = _labelCount++;
        _labels[index] = CreateLabel(in probe, handle, nodeId, cold, nextLabelIdx);
        return index;
    }

    private static HotTtLabel CreateLabel(in HotTtProbeData probe, HotStateHandle handle, int nodeId, HotColdSidecar? cold, int nextLabelIdx)
        => new()
        {
            StateHandle = handle,
            NodeId = nodeId,
            Cold = cold,
            Quality = probe.Quality,
            NextLabelIdx = nextLabelIdx,
            PackedLength = (uint)handle.Length <= ushort.MaxValue ? (ushort)handle.Length : (ushort)0,
            Active = true,
        };

    private void GrowTable()
    {
        HotTtEntry[] oldEntries = _entries;
        int oldCapacity = _mask + 1;
        int newCapacity = oldCapacity << 1;
        HotTtEntry[] newEntries = RentZeroedEntries(newCapacity);
        int newMask = newCapacity - 1;
        uint gen = _generation;

        for (int i = 0; i < oldCapacity; i++)
        {
            ref readonly HotTtEntry old = ref oldEntries[i];
            if (old.Generation != gen)
                continue;

            int dst = (int)(old.Hash.Lo & (ulong)newMask);
            while (newEntries[dst].Generation == gen)
                dst = (dst + 1) & newMask;
            newEntries[dst] = old;
        }

        _entries = newEntries;
        _mask = newMask;
        _tableVersion++;
        _lastCheckSlot = -1;
        _lastCheckVersion = -1;
        ArrayPool<HotTtEntry>.Shared.Return(oldEntries, clearArray: false);
    }

    private void GrowLabels()
    {
        HotTtLabel[] oldLabels = _labels;
        int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)(oldLabels.Length * 2));
        HotTtLabel[] newLabels = ArrayPool<HotTtLabel>.Shared.Rent(newCapacity);
        Array.Copy(oldLabels, 0, newLabels, 0, _labelCount);
        _labels = newLabels;
        ArrayPool<HotTtLabel>.Shared.Return(oldLabels, clearArray: true);
    }

    private static HotTtEntry[] RentZeroedEntries(int powerOfTwoCapacity)
    {
        HotTtEntry[] rented = ArrayPool<HotTtEntry>.Shared.Rent(powerOfTwoCapacity);
        Array.Clear(rented, 0, powerOfTwoCapacity);
        return rented;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_entries.Length > 0)
        {
            ArrayPool<HotTtEntry>.Shared.Return(_entries, clearArray: false);
            _entries = [];
        }
        if (_labels.Length > 0)
        {
            ArrayPool<HotTtLabel>.Shared.Return(_labels, clearArray: true);
            _labels = [];
        }
    }
}
