using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver.HotSearch;

/// <summary>
/// Continuation-track permission flags that uniquely govern whether a Play-phase node is a
/// forced <c>EndTurn</c> boundary and which terminal victories are admissible in the bound.
/// </summary>
[Flags]
internal enum HotForcedEndTurnTrackFlags : byte
{
    None = 0,
    AllowPaidInContinuation = 1 << 0,
    AllowFreeInContinuation = 1 << 1,
    AllowForcedInContinuation = 1 << 2,
    PaidTrackRequiresSpend = 1 << 3,
    CanUseMoreExplicitPotions = 1 << 4,
    AllowPaidGeneratedInContinuation = 1 << 5,
}

/// <summary>
/// Exact value-type path/policy constraint key paired with canonicalized packed state bytes and
/// <see cref="HotColdSidecar"/> inside <see cref="HotForcedEndTurnBoundCache"/>.
/// Verified field-by-field alongside <see cref="HotHash.PackedEquals"/> so hash collisions can
/// never alias incompatible states, policies, or potion-track constraints.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct HotForcedEndTurnConstraintKey : IEquatable<HotForcedEndTurnConstraintKey>
{
    public readonly int CurrentNetPotionCostCenti;
    public readonly ushort CurrentPotionMask;
    public readonly byte PolicyId;
    public readonly byte CurrentOptionalPaidCount;
    public readonly byte CurrentExplicitPotionCount;
    public readonly byte CurrentPotionCount;
    public readonly HotForcedEndTurnTrackFlags TrackFlags;

    public HotForcedEndTurnConstraintKey(
        byte policyId,
        ushort currentPotionMask,
        byte currentOptionalPaidCount,
        byte currentExplicitPotionCount,
        byte currentPotionCount,
        int currentNetPotionCostCenti,
        HotForcedEndTurnTrackFlags trackFlags)
    {
        CurrentNetPotionCostCenti = currentNetPotionCostCenti;
        CurrentPotionMask = currentPotionMask;
        PolicyId = policyId;
        CurrentOptionalPaidCount = currentOptionalPaidCount;
        CurrentExplicitPotionCount = currentExplicitPotionCount;
        CurrentPotionCount = currentPotionCount;
        TrackFlags = trackFlags;
    }

    public bool AllowPaidInContinuation => (TrackFlags & HotForcedEndTurnTrackFlags.AllowPaidInContinuation) != 0;
    public bool AllowFreeInContinuation => (TrackFlags & HotForcedEndTurnTrackFlags.AllowFreeInContinuation) != 0;
    public bool AllowForcedInContinuation => (TrackFlags & HotForcedEndTurnTrackFlags.AllowForcedInContinuation) != 0;
    public bool PaidTrackRequiresSpend => (TrackFlags & HotForcedEndTurnTrackFlags.PaidTrackRequiresSpend) != 0;
    public bool CanUseMoreExplicitPotions => (TrackFlags & HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions) != 0;
    public bool AllowPaidGeneratedInContinuation => (TrackFlags & HotForcedEndTurnTrackFlags.AllowPaidGeneratedInContinuation) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(HotForcedEndTurnConstraintKey other)
        => CurrentNetPotionCostCenti == other.CurrentNetPotionCostCenti
            && CurrentPotionMask == other.CurrentPotionMask
            && PolicyId == other.PolicyId
            && CurrentOptionalPaidCount == other.CurrentOptionalPaidCount
            && CurrentExplicitPotionCount == other.CurrentExplicitPotionCount
            && CurrentPotionCount == other.CurrentPotionCount
            && TrackFlags == other.TrackFlags;

    public override bool Equals(object? obj)
        => obj is HotForcedEndTurnConstraintKey other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(
            CurrentNetPotionCostCenti,
            CurrentPotionMask,
            PolicyId,
            CurrentOptionalPaidCount,
            CurrentExplicitPotionCount,
            CurrentPotionCount,
            (byte)TrackFlags);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ComputeBucketHash(in HotHash128 stateHash)
    {
        unchecked
        {
            ulong k0 = (ulong)(uint)CurrentNetPotionCostCenti
                | ((ulong)CurrentPotionMask << 32)
                | ((ulong)PolicyId << 48)
                | ((ulong)(byte)TrackFlags << 56);
            ulong k1 = (ulong)CurrentOptionalPaidCount
                | ((ulong)CurrentExplicitPotionCount << 8)
                | ((ulong)CurrentPotionCount << 16);
            ulong h = stateHash.Lo ^ (stateHash.Hi * 0x9E3779B97F4A7C15UL);
            h = (h ^ k0) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ k1) * 0x94D049BB133111EBUL;
            return h ^ (h >> 31);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotForcedEndTurnCacheEntry
{
    public HotHash128 Hash;
    public HotStateHandle StateHandle;
    public HotColdSidecar? Cold;
    public HotForcedEndTurnConstraintKey Key;
    public HotTrackUpperBound Bound;
    public uint Generation;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HotPendingForcedBoundEntry
{
    public HotHash128 Hash;
    public HotStateHandle StagedHandle;
    public HotColdSidecar? Cold;
    public HotForcedEndTurnConstraintKey Key;
    public HotTrackUpperBound Bound;
}

/// <summary>
/// Bounded, zero-hot-path-allocation open-addressed cache of certified 1-turn forced-<c>EndTurn</c>
/// upper bounds shared across waves, portfolio passes, and Suffix LNS jobs.
/// Read-only during parallel worker waves and committed in strict deterministic parent order on
/// the coordinator thread; every hit verifies exact <see cref="HotHash.PackedEquals"/> +
/// <see cref="HotColdSidecar"/> + exact <see cref="HotSearchPolicy"/> + path/track constraint equality.
/// </summary>
internal sealed class HotForcedEndTurnBoundCache : IDisposable
{
    internal const int TableSize = 8_192; // power of 2
    internal const int TableMask = TableSize - 1;
    internal const int MaxProbes = 8;
    internal const int MaxRegisteredPolicies = 8;
    internal const long MaxPackedArenaBytes = 6L * 1024 * 1024;
    private const int CacheSlabPayloadBytes = (256 * 1024) - HotLimits.MaxPackedStateBytes;

    private readonly HotForcedEndTurnCacheEntry[] _entries = new HotForcedEndTurnCacheEntry[TableSize];
    private readonly PackedStateArena _packedArena = new(blockPayloadBytes: CacheSlabPayloadBytes);
    private readonly HotSearchPolicy[] _registeredPolicies = new HotSearchPolicy[MaxRegisteredPolicies];
    private HotRules? _rules;
    private int _registeredPolicyCount;
    private uint _generation = 1;
    private int _activeEntries;
    private bool _disposed;

    public int ActiveEntryCount => _activeEntries;

    /// <summary>
    /// Resolves an exact policy slot ID (0..7) for <paramref name="rules"/> and <paramref name="policy"/>
    /// on the coordinator thread before a wave or L2 pass. Resets the cache if <paramref name="rules"/>
    /// changed or the policy table filled.
    /// </summary>
    public byte ResolvePolicyId(HotRules rules, in HotSearchPolicy policy)
    {
        if (!ReferenceEquals(_rules, rules))
        {
            Reset(rules);
        }

        for (int i = 0; i < _registeredPolicyCount; i++)
        {
            if (HotForcedEndTurnBoundEngine.PolicyBoundsEqual(in _registeredPolicies[i], in policy))
                return (byte)i;
        }

        if (_registeredPolicyCount >= MaxRegisteredPolicies)
            Reset(rules);

        byte id = (byte)_registeredPolicyCount++;
        _registeredPolicies[id] = policy;
        return id;
    }

    public void Reset(HotRules? nextRules = null)
    {
        if (_disposed)
            return;

        if (_activeEntries > 0)
        {
            for (int i = 0; i < _entries.Length; i++)
                _entries[i].Cold = null;
        }
        Array.Clear(_registeredPolicies, 0, _registeredPolicyCount);
        _registeredPolicyCount = 0;
        _activeEntries = 0;
        _packedArena.Reset(retainBlocks: true);
        _rules = nextRules;
        _generation++;
        if (_generation == 0)
        {
            Array.Clear(_entries);
            _generation = 1;
        }
    }

    /// <summary>
    /// Thread-safe lock-free read-only probe used by parallel workers during <c>StageWave</c>
    /// and directly by L2 frontier tightening on the coordinator thread. Zero managed allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(
        in HotHash128 stateHash,
        ReadOnlySpan<byte> packedSpan,
        HotColdSidecar? cold,
        in HotForcedEndTurnConstraintKey key,
        out HotTrackUpperBound bound)
    {
        if (_activeEntries == 0)
        {
            bound = default;
            return false;
        }

        uint gen = _generation;
        int start = (int)(key.ComputeBucketHash(in stateHash) & TableMask);
        HotForcedEndTurnCacheEntry[] entries = _entries;

        for (int probe = 0; probe < MaxProbes; probe++)
        {
            ref readonly HotForcedEndTurnCacheEntry entry = ref entries[(start + probe) & TableMask];
            if (entry.Generation != gen)
            {
                bound = default;
                return false;
            }

            if (entry.Hash == stateHash
                && entry.Key.Equals(key)
                && entry.StateHandle.Length == packedSpan.Length
                && HotHash.PackedEquals(_packedArena.GetSpan(entry.StateHandle), entry.Cold, packedSpan, cold))
            {
                bound = entry.Bound;
                return true;
            }
        }

        bound = default;
        return false;
    }

    /// <summary>
    /// Coordinator-thread-only insertion (called in strict parent-index order after <c>StageWave</c>
    /// or directly in L2). Respects bounded arena capacity and exact <see cref="HotHash.PackedEquals"/>.
    /// </summary>
    public bool TryInsert(
        in HotHash128 stateHash,
        ReadOnlySpan<byte> packedSpan,
        HotColdSidecar? cold,
        in HotForcedEndTurnConstraintKey key,
        in HotTrackUpperBound bound)
    {
        if (_disposed || packedSpan.IsEmpty)
            return false;

        uint gen = _generation;
        int start = (int)(key.ComputeBucketHash(in stateHash) & TableMask);
        HotForcedEndTurnCacheEntry[] entries = _entries;
        int emptySlot = -1;

        for (int probe = 0; probe < MaxProbes; probe++)
        {
            int slot = (start + probe) & TableMask;
            ref readonly HotForcedEndTurnCacheEntry entry = ref entries[slot];
            if (entry.Generation != gen)
            {
                emptySlot = slot;
                break;
            }

            if (entry.Hash == stateHash
                && entry.Key.Equals(key)
                && entry.StateHandle.Length == packedSpan.Length
                && HotHash.PackedEquals(_packedArena.GetSpan(entry.StateHandle), entry.Cold, packedSpan, cold))
            {
                return false; // Already cached with identical exact state + constraints.
            }
        }

        if (emptySlot < 0)
            return false;

        long aligned = (packedSpan.Length + 7) & ~7;
        if (_packedArena.TotalCommittedBytes + aligned > MaxPackedArenaBytes)
            return false;

        Span<byte> dst = _packedArena.Reserve(packedSpan.Length);
        packedSpan.CopyTo(dst);
        HotStateHandle handle = _packedArena.CommitReserved(packedSpan.Length);

        entries[emptySlot] = new HotForcedEndTurnCacheEntry
        {
            Hash = stateHash,
            StateHandle = handle,
            Cold = cold,
            Key = key,
            Bound = bound,
            Generation = gen,
        };
        _activeEntries++;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Array.Clear(_entries);
        Array.Clear(_registeredPolicies);
        _registeredPolicyCount = 0;
        _activeEntries = 0;
        _rules = null;
        _packedArena.Dispose();
    }
}

/// <summary>
/// Certified 1-turn forced-<c>EndTurn</c> lower-bound lookahead engine using the real
/// <see cref="HotCombatEngine"/> with zero hot-path managed allocations.
/// </summary>
internal static class HotForcedEndTurnBoundEngine
{
    internal const int MaxLookaheadChoiceCompletions = 8;
    internal const int MaxLookaheadChoiceQueue = 16;

    /// <summary>
    /// Resolves continuation paid-potion permissions consistently with normal expansion
    /// (<see cref="HotPotionPolicy.CanUseEntropicGeneratedBeyondPaidCap"/>): when a restricted
    /// <paramref name="maxOptionalPaidPotions"/> cap is reached after consuming root <c>EntropicBrew</c>,
    /// root paid potions remain blocked while combat-generated paid potions stay legal.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ResolveContinuationPaidPermissions(
        in CombatHotState state,
        ushort currentPotionMask,
        int currentOptionalPaidCount,
        in HotSearchPolicy policy,
        bool allowPaidOptionalPotionsInContinuation,
        int maxOptionalPaidPotions,
        out bool allowPaidInContinuation,
        out bool allowPaidGeneratedInContinuation)
    {
        if (!allowPaidOptionalPotionsInContinuation)
        {
            allowPaidInContinuation = false;
            allowPaidGeneratedInContinuation = false;
            return;
        }

        bool underPaidCap = maxOptionalPaidPotions < 0 || currentOptionalPaidCount < maxOptionalPaidPotions;
        allowPaidInContinuation = underPaidCap;
        allowPaidGeneratedInContinuation = underPaidCap
            || HotPotionPolicy.CanUseEntropicGeneratedBeyondPaidCap(
                in state, currentPotionMask, in policy, maxOptionalPaidPotions);
    }

    /// <summary>
    /// Strictly verifies that <paramref name="s"/> is in <see cref="PlayerTurnPhase.Play"/> with no
    /// pending turn setup, no legal playable hand cards, and no legal usable potions permitted under
    /// the target continuation track—so <see cref="HotActionKind.EndTurn"/> is provably the UNIQUE
    /// legal action available from this node in the target track.
    /// </summary>
    public static bool IsForcedTurnBoundary(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        in HotSearchPolicy policy,
        bool allowPaidInContinuation,
        bool allowFreeInContinuation,
        bool allowForcedInContinuation,
        bool canUseMoreExplicitPotions,
        bool allowPaidGeneratedInContinuation = false)
    {
        if (!HotCombatEngine.IsInProgress(in s)
            || s.TerminalOutcome != HotCombatOutcome.Ongoing
            || s.CurrentSide != HotCombatSide.Player
            || (s.Player.Flags & HotCreatureFlags.Alive) == 0
            || HotCombatEngine.HasPendingTurnSetup(in s)
            || s.PlayerPhase != (byte)PlayerTurnPhase.Play
            || (s.CombatFlags & (HotCombatFlags.IsAboutToLose | HotCombatFlags.BattlewornDummyTimedOut)) != 0)
        {
            return false;
        }

        // Critical soundness red line: check potions BEFORE cards or alongside cards—if ANY potion
        // in the belt is legally usable under the target track permissions, this is NOT an EndTurn-only boundary!
        if (canUseMoreExplicitPotions
            && (allowPaidInContinuation || allowPaidGeneratedInContinuation || allowFreeInContinuation || allowForcedInContinuation)
            && HasAnyLegalPotionInTrack(
                in s,
                rules,
                in policy,
                allowPaidInContinuation,
                allowPaidGeneratedInContinuation,
                allowFreeInContinuation,
                allowForcedInContinuation))
        {
            return false;
        }

        // Exact authoritative card legality check via HotCombatEngine (dst length 1 returns immediately
        // with PlayCard on the first playable card, TurnSetup if pending, or EndTurn iff 0 playable cards!).
        Span<HotAction> probe = stackalloc HotAction[1];
        int count;
        try
        {
            count = HotCombatEngine.EnumerateLegalActions(
                in s,
                cold,
                rules,
                probe,
                policy.NeverPlayCardDefIds,
                includePotions: false);
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }

        return count == 1 && probe[0].Kind == HotActionKind.EndTurn;
    }

    private static bool HasAnyLegalPotionInTrack(
        in CombatHotState s,
        HotRules rules,
        in HotSearchPolicy policy,
        bool allowPaidInContinuation,
        bool allowPaidGeneratedInContinuation,
        bool allowFreeInContinuation,
        bool allowForcedInContinuation)
    {
        int slotCount = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        if (slotCount <= 0)
            return false;

        int livingEnemyCheck = -1; // lazily computed only when an AnyEnemy potion is present
        for (int slot = 0; slot < slotCount; slot++)
        {
            ushort pDefId = s.Potions[slot];
            if (pDefId == 0 || pDefId >= rules.Potions.Length)
                continue;

            HotPotionDef pDef = rules.Potions[pDefId];
            if (!pDef.IsCombatUsable && !HotPotionPolicy.IsDefCombatUsable(pDef))
                continue;

            if (pDef.Target == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy)
            {
                if (livingEnemyCheck < 0)
                    livingEnemyCheck = HasAnyLivingEnemy(in s) ? 1 : 0;
                if (livingEnemyCheck == 0)
                    continue;
            }

            ushort slotBit = (ushort)(1 << slot);
            bool isGenerated = (s.CombatGeneratedPotionMask & slotBit) != 0;
            HotCustomPotionId pId = HotPotionPolicy.ResolvePotionId(pDef);
            bool isZeroCost = PotionValuationRegistry.HasZeroCarryValue(pId, pDef.Rarity);

            if (isGenerated)
            {
                if (isZeroCost ? allowFreeInContinuation : (allowPaidInContinuation || allowPaidGeneratedInContinuation))
                    return true;
                continue;
            }

            if ((policy.DisabledPotionSlotMask & slotBit) != 0)
                continue;

            if ((policy.ForcedPotionSlotMask & slotBit) != 0)
            {
                if (allowForcedInContinuation)
                    return true;
                continue;
            }

            if (isZeroCost)
            {
                if (allowFreeInContinuation)
                    return true;
            }
            else
            {
                if (allowPaidInContinuation)
                    return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyLivingEnemy(in CombatHotState s)
    {
        int rosterCount = Math.Min((int)s.RosterCount, HotLimits.MaxEnemies);
        for (int r = 0; r < rosterCount; r++)
        {
            byte slot = s.ActiveEnemyRoster[r];
            if (slot < HotLimits.MaxEnemies && (s.Enemies[slot].Vital.Flags & HotCreatureFlags.Alive) != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Computes the exact certified 1-turn forced-<c>EndTurn</c> upper bound for a canonicalized
    /// forced-turn-boundary state <paramref name="canonicalPreEndTurnState"/> using caller-owned
    /// reusable scratch buffers (0 B managed heap allocation on the hot path).
    /// Returns <see cref="HotTrackUpperBound.Unbounded"/> if simulation fails, hits a capacity limit,
    /// or branches into more than <see cref="MaxLookaheadChoiceCompletions"/> choice completions.
    /// </summary>
    public static HotTrackUpperBound ComputeUncached(
        in CombatHotState canonicalPreEndTurnState,
        HotColdSidecar? canonicalPreEndTurnCold,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotForcedEndTurnConstraintKey key,
        ref CombatHotState baseStateBuf,
        ref CombatHotState workStateBuf,
        HotExecScratch scratch,
        HotChoiceSelection[] optBuf,
        HotChoicePrefix[] layerA,
        HotChoicePrefix[] layerB)
    {
        CombatHotState.CopyLiveFrom(in canonicalPreEndTurnState, ref baseStateBuf);
        HotParallelExpander.AssignDeterministicCardUids(ref baseStateBuf);

        CombatHotState.CopyLiveFrom(in baseStateBuf, ref workStateBuf);
        HotColdSidecar? prefixCold = canonicalPreEndTurnCold;

        HotStepResult preRes;
        try
        {
            preRes = HotCombatEngine.StepEndTurnBeforePlayerStart(
                ref workStateBuf,
                ref prefixCold,
                rules,
                scratch,
                default);
        }
        catch (HotCapacityExceededException)
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (!preRes.Executed)
            return HotTrackUpperBound.Unbounded;

        if (preRes.NeedsChoice)
        {
            return TryComputeChoiceEnvelope(
                in baseStateBuf,
                canonicalPreEndTurnCold,
                firstPausedCold: prefixCold,
                isStartTurnPrefix: false,
                in canonicalPreEndTurnState,
                rules,
                in policy,
                in key,
                ref workStateBuf,
                scratch,
                optBuf,
                layerA,
                layerB,
                out HotTrackUpperBound choiceBound)
                ? choiceBound
                : HotTrackUpperBound.Unbounded;
        }

        // Combat already terminated during PlayerTurnEnd or EnemyTurn (Defeat, EventDefeat, or Thorns/Poison Victory!).
        if (preRes.Outcome != HotCombatOutcome.Ongoing || !HotCombatEngine.IsInProgress(in workStateBuf))
        {
            return ComputeLeafUpperBound(in canonicalPreEndTurnState, in workStateBuf, prefixCold, rules, in policy, in key);
        }

        // Capture post-enemy-turn prefix into baseStateBuf in case StepStartPlayerTurn prompts choices.
        CombatHotState.CopyLiveFrom(in workStateBuf, ref baseStateBuf);
        HotColdSidecar? turnCold = prefixCold;

        HotStepResult startRes;
        try
        {
            startRes = HotCombatEngine.StepStartPlayerTurn(
                ref workStateBuf,
                ref turnCold,
                rules,
                scratch,
                default);
        }
        catch (HotCapacityExceededException)
        {
            return HotTrackUpperBound.Unbounded;
        }

        if (!startRes.Executed)
            return HotTrackUpperBound.Unbounded;

        if (!startRes.NeedsChoice)
        {
            return ComputeLeafUpperBound(in canonicalPreEndTurnState, in workStateBuf, turnCold, rules, in policy, in key);
        }

        return TryComputeChoiceEnvelope(
            in baseStateBuf,
            prefixCold,
            firstPausedCold: turnCold,
            isStartTurnPrefix: true,
            in canonicalPreEndTurnState,
            rules,
            in policy,
            in key,
            ref workStateBuf,
            scratch,
            optBuf,
            layerA,
            layerB,
            out HotTrackUpperBound startChoiceBound)
            ? startChoiceBound
            : HotTrackUpperBound.Unbounded;
    }

    private static bool TryComputeChoiceEnvelope(
        in CombatHotState replayBaseState,
        HotColdSidecar? replayBaseCold,
        HotColdSidecar? firstPausedCold,
        bool isStartTurnPrefix,
        in CombatHotState originalPreEndTurnState,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotForcedEndTurnConstraintKey key,
        ref CombatHotState workStateBuf,
        HotExecScratch scratch,
        HotChoiceSelection[] optBuf,
        HotChoicePrefix[] layerA,
        HotChoicePrefix[] layerB,
        out HotTrackUpperBound envelope)
    {
        envelope = HotTrackUpperBound.Dead;

        int rawFirstCount;
        try
        {
            rawFirstCount = HotCombatEngine.EnumerateChoiceOptions(
                in workStateBuf,
                firstPausedCold,
                rules,
                scratch,
                optBuf,
                policy.NeverPlayCardDefIds);
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }

        if (rawFirstCount <= 0 || rawFirstCount > MaxLookaheadChoiceQueue || rawFirstCount >= optBuf.Length)
            return false;

        ushort firstGroupSeq = scratch.PendingChoiceGroupSeq;
        HotChoiceGroupFlags firstGroupFlags = scratch.PendingChoiceGroupFlags;

        HotChoicePrefix[] currLayer = layerA;
        HotChoicePrefix[] nextLayer = layerB;
        int currCount = 0;

        for (int i = 0; i < rawFirstCount; i++)
        {
            HotChoiceSelection opt = optBuf[i];
            HotChoicePrefix pfx = default;
            pfx.Selections[0] = opt;
            pfx.Count = 1;
            pfx.LastGroupSeq = firstGroupSeq;
            pfx.LastGroupFlags = firstGroupFlags;
            pfx.LastChoiceUid = opt.Kind == HotChoiceKind.None ? (ushort)0 : opt.CardUidOrIndex;
            currLayer[currCount++] = pfx;
        }

        int resolvedCount = 0;
        while (currCount > 0)
        {
            int nextCount = 0;
            for (int idx = 0; idx < currCount; idx++)
            {
                HotChoicePrefix pfx = currLayer[idx];
                CombatHotState.CopyLiveFrom(in replayBaseState, ref workStateBuf);
                HotColdSidecar? branchCold = replayBaseCold;

                HotStepResult res;
                try
                {
                    res = isStartTurnPrefix
                        ? HotCombatEngine.StepStartPlayerTurn(ref workStateBuf, ref branchCold, rules, scratch, pfx.AsSpan())
                        : HotCombatEngine.Step(ref workStateBuf, ref branchCold, rules, scratch, HotAction.EndTurn(), pfx.AsSpan());
                }
                catch (HotCapacityExceededException)
                {
                    return false;
                }

                if (!res.Executed)
                    return false;

                if (!res.NeedsChoice)
                {
                    resolvedCount++;
                    if (resolvedCount > MaxLookaheadChoiceCompletions)
                        return false;

                    HotTrackUpperBound leafBound = ComputeLeafUpperBound(
                        in originalPreEndTurnState, in workStateBuf, branchCold, rules, in policy, in key);
                    envelope = HotTrackUpperBound.UnionOf(in envelope, in leafBound);
                    if (!envelope.IsBounded)
                        return true;
                }
                else
                {
                    if (pfx.Count >= HotLimits.MaxChoicesPerAction)
                        return false;

                    int subOptCount;
                    try
                    {
                        subOptCount = HotCombatEngine.EnumerateChoiceOptions(
                            in workStateBuf,
                            branchCold,
                            rules,
                            scratch,
                            optBuf,
                            policy.NeverPlayCardDefIds);
                    }
                    catch (HotCapacityExceededException)
                    {
                        return false;
                    }

                    if (subOptCount <= 0 || subOptCount >= optBuf.Length)
                        return false;

                    ushort subGroupSeq = scratch.PendingChoiceGroupSeq;
                    HotChoiceGroupFlags subGroupFlags = scratch.PendingChoiceGroupFlags;
                    bool sameGroup = subGroupSeq != 0 && subGroupSeq == pfx.LastGroupSeq;
                    bool enforceCanonicalUid = sameGroup
                        && (subGroupFlags & HotChoiceGroupFlags.Unordered) != 0
                        && IsPileChoiceKind(scratch.PendingChoiceKind);

                    for (int sIdx = 0; sIdx < subOptCount; sIdx++)
                    {
                        HotChoiceSelection opt = optBuf[sIdx];
                        if (opt.Kind != HotChoiceKind.None && enforceCanonicalUid && opt.CardUidOrIndex <= pfx.LastChoiceUid)
                            continue;

                        if (nextCount >= MaxLookaheadChoiceQueue)
                            return false;

                        HotChoicePrefix nextPfx = pfx;
                        nextPfx.Selections[nextPfx.Count] = opt;
                        nextPfx.Count++;
                        nextPfx.LastGroupSeq = subGroupSeq;
                        nextPfx.LastGroupFlags = subGroupFlags;
                        if (opt.Kind != HotChoiceKind.None)
                            nextPfx.LastChoiceUid = opt.CardUidOrIndex;
                        nextLayer[nextCount++] = nextPfx;
                    }
                }
            }

            (currLayer, nextLayer) = (nextLayer, currLayer);
            currCount = nextCount;
        }

        return resolvedCount > 0;
    }

    internal static HotTrackUpperBound ComputeLeafUpperBound(
        in CombatHotState preEndTurnState,
        in CombatHotState leafState,
        HotColdSidecar? leafCold,
        HotRules? rules,
        in HotSearchPolicy policy,
        in HotForcedEndTurnConstraintKey key)
    {
        if (policy.BrightestFlameEffectiveMaxHpLimit.HasValue
            && !policy.AllowsBrightestFlame(leafState.BrightestFlameMaxHpSpent))
        {
            return HotTrackUpperBound.Dead;
        }

        HotFastSummary summary = HotEvaluator.ExtractStage1(in leafState, in policy, leafCold, rules);

        // Leaf Case 1: Defeat, EventDefeat, DeathSave consumed, or irreversible Theft gold forfeit ->
        // provably zero clean surviving victories reachable!
        if (summary.IsDefeat
            || summary.IsEventDefeat
            || summary.DeathSaveUseCount > 0
            || (policy.TheftPolicy == SolverTheftPolicy.PreserveResources && summary.ForfeitsGold))
        {
            return HotTrackUpperBound.Dead;
        }

        byte autoPotionDelta = HotParallelExpander.DetectAutoPotionDelta(in preEndTurnState, in leafState, explicitPotionDelta: 0);
        int leafTotalPotionCount = Math.Min(byte.MaxValue, key.CurrentPotionCount + autoPotionDelta);
        int leafTurn = Math.Clamp(summary.Turn, 0, byte.MaxValue);
        int minBattleHpLost = (int)Math.Min((long)policy.BattleHpLostSoFar + summary.HpLost, int.MaxValue);

        // Leaf Case 2: Immediate Clean Surviving Victory during EndTurn (e.g., Thorns / Poison / Orbs / MercuryHourglass).
        if (summary.IsVictory)
        {
            if (policy.TheftPolicy == SolverTheftPolicy.PreserveResources
                && (summary.OutstandingStolen > 0 || summary.ForfeitsGold))
            {
                return HotTrackUpperBound.Dead;
            }
            if ((key.CurrentPotionMask & policy.ForcedPotionSlotMask) != policy.ForcedPotionSlotMask)
                return HotTrackUpperBound.Dead;
            if (policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne
                && key.CurrentExplicitPotionCount < policy.MinimumRequiredPotionUses)
            {
                return HotTrackUpperBound.Dead;
            }
            if (key.PaidTrackRequiresSpend && key.CurrentOptionalPaidCount == 0)
                return HotTrackUpperBound.Dead;

            long rawMaxHpDelta = (long)policy.InitialPlayerMaxHp - summary.PlayerMaxHp;
            if (rawMaxHpDelta < short.MinValue || rawMaxHpDelta > short.MaxValue)
                return HotTrackUpperBound.Unbounded;

            int endMaxHp = Math.Max(1, summary.PlayerMaxHp);
            int postCombatHeal = HotRouteQuality.RankedPostCombatRelicHeal(
                policy.PostCombatRelicHeal,
                completeVictory: true,
                summary.PlayerHp,
                endMaxHp);
            int feedMaxHpExcluded = summary.FeedCount * policy.FeedMaxHpPerKill;
            int netHpDeltaCenti = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                endPlayerHp: summary.PlayerHp,
                postCombatMonotoneHeal: postCombatHeal,
                initialPlayerHp: policy.InitialPlayerHp,
                endPlayerMaxHp: endMaxHp,
                initialPlayerMaxHp: policy.InitialPlayerMaxHp,
                deathSaveHpRestored: summary.DeathSaveHpRestored,
                growthHpCredit: policy.EconomicGrowthHp(summary.GrowthHpCredit, summary.AlchemizeCount),
                deathSaveUseCount: summary.DeathSaveUseCount,
                potionInventoryCreditHp: summary.PotionInventoryCreditHp,
                bossHpRelief: policy.StrategicBossHpRelief,
                ignoreLongTermRewards: policy.IgnoreLongTermRewards,
                relicHpCredit: summary.RelicHpCredit,
                relicHealingHpCredit: summary.RelicHealingHpCredit,
                feedMaxHpExcluded: feedMaxHpExcluded);
            long vCenti = (long)netHpDeltaCenti - key.CurrentNetPotionCostCenti;
            if (vCenti <= int.MinValue || vCenti >= long.MaxValue)
                return HotTrackUpperBound.Unbounded;

            int minVictoryPotions = (int)Math.Min((long)policy.BattlePotionsUsedSoFar + leafTotalPotionCount, int.MaxValue);
            bool winHasGrowthUpside = summary.GrowthHpCredit > 0
                || summary.GrowthRewardCount > 0
                || (policy.HasPotentialGrowthUpside && !policy.CanSubtreeBecomeBounded);
            return new HotTrackUpperBound(
                isBounded: true,
                maxValueCenti: vCenti,
                maxNetHpDeltaCenti: netHpDeltaCenti,
                requiresAllTargets: policy.HasAnyStrategyTargets,
                hasUnboundedGrowthUpside: winHasGrowthUpside,
                minProjectedBattleHpLost: minBattleHpLost,
                minProjectedBattlePotions: minVictoryPotions,
                minCombatEndedTurn: leafTurn,
                minEnemyHp: summary.EnemyHpSum,
                maxVictoryScore: long.MaxValue);
        }

        // Leaf Case 3: Ongoing state at start of next turn—apply existing admissible upper bound.
        long nodeMaxV;
        int nodeMaxHpDelta;
        byte minAddedPaidPotions = 0;
        bool bounded;
        int effectiveMaxPotionUses = key.CanUseMoreExplicitPotions ? -1 : key.CurrentExplicitPotionCount;
        if (key.PaidTrackRequiresSpend)
        {
            bounded = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBoundWithMinPotions(
                playerHp: summary.PlayerHp,
                playerMaxHp: summary.PlayerMaxHp,
                deathSaveUseCount: summary.DeathSaveUseCount,
                potionInventoryCreditHp: summary.PotionInventoryCreditHp,
                emptyPotionSlots: summary.EmptyPotionSlots,
                potionMask: key.CurrentPotionMask,
                optionalPaidPotionCount: key.CurrentOptionalPaidCount,
                currentNetPotionCostCenti: key.CurrentNetPotionCostCenti,
                in policy,
                out nodeMaxV,
                out nodeMaxHpDelta,
                out minAddedPaidPotions,
                activeRegenStacks: summary.ActiveRegenStacks,
                combatGeneratedPotionMask: summary.CombatGeneratedPotionMask,
                isVictory: false,
                currentExplicitPotionCount: key.CurrentExplicitPotionCount,
                maxPotionUses: effectiveMaxPotionUses,
                subtreeHazards: summary.SubtreeHazardFlags,
                nodeGrowthHpCredit: summary.GrowthHpCredit,
                nodeAlchemizeCount: summary.AlchemizeCount);
        }
        else
        {
            bounded = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                playerHp: summary.PlayerHp,
                playerMaxHp: summary.PlayerMaxHp,
                deathSaveUseCount: summary.DeathSaveUseCount,
                potionInventoryCreditHp: summary.PotionInventoryCreditHp,
                emptyPotionSlots: summary.EmptyPotionSlots,
                potionMask: key.CurrentPotionMask,
                currentNetPotionCostCenti: key.CurrentNetPotionCostCenti,
                allowPaidOptionalPotions: key.AllowPaidInContinuation || key.AllowPaidGeneratedInContinuation,
                in policy,
                out nodeMaxV,
                out nodeMaxHpDelta,
                activeRegenStacks: summary.ActiveRegenStacks,
                combatGeneratedPotionMask: summary.CombatGeneratedPotionMask,
                isVictory: false,
                currentExplicitPotionCount: key.CurrentExplicitPotionCount,
                currentOptionalPaidPotionCount: key.CurrentOptionalPaidCount,
                maxPotionUses: effectiveMaxPotionUses,
                subtreeHazards: summary.SubtreeHazardFlags,
                nodeGrowthHpCredit: summary.GrowthHpCredit,
                nodeAlchemizeCount: summary.AlchemizeCount);
        }

        if (!bounded)
            return HotTrackUpperBound.Unbounded;
        if (nodeMaxV == long.MinValue)
            return HotTrackUpperBound.Dead;

        int minNodePotions;
        if (key.PaidTrackRequiresSpend)
        {
            int trackFloor = Math.Max(policy.MinimumRequiredPotionUses, policy.ForcedDirectiveCount + 1);
            int remForced = BitOperations.PopCount((uint)(policy.ForcedPotionSlotMask & ~key.CurrentPotionMask));
            int minAddedTotal = remForced + (key.CurrentOptionalPaidCount > 0
                ? (int)minAddedPaidPotions
                : Math.Max(1, (int)minAddedPaidPotions));
            minNodePotions = Math.Max(leafTotalPotionCount + minAddedTotal, trackFloor);
        }
        else
        {
            minNodePotions = Math.Max(leafTotalPotionCount, policy.MinimumRequiredPotionUses);
        }

        bool leafScanned = (summary.SubtreeHazardFlags & HotSubtreeHazardFlags.Scanned) != 0;
        bool leafHasGrowthUpside = leafScanned
            ? ((summary.SubtreeHazardFlags & HotSubtreeHazardFlags.GrowthUpside) != 0
                || summary.GrowthHpCredit > 0
                || summary.GrowthRewardCount > 0
                || policy.HasPureGrowthTargets)
            : policy.HasPotentialGrowthUpside;

        return new HotTrackUpperBound(
            isBounded: true,
            maxValueCenti: nodeMaxV,
            maxNetHpDeltaCenti: nodeMaxHpDelta,
            requiresAllTargets: policy.HasAnyStrategyTargets,
            hasUnboundedGrowthUpside: leafHasGrowthUpside,
            minProjectedBattleHpLost: minBattleHpLost,
            minProjectedBattlePotions: (int)Math.Min((long)policy.BattlePotionsUsedSoFar + minNodePotions, int.MaxValue),
            minCombatEndedTurn: leafTurn,
            minEnemyHp: 0,
            maxVictoryScore: long.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPileChoiceKind(HotChoiceKind kind)
        => kind is HotChoiceKind.HandCard or HotChoiceKind.DrawPile or HotChoiceKind.DiscardPile or HotChoiceKind.ExhaustPile;

    /// <summary>
    /// Exact zero-allocation field-by-field comparison of every <see cref="HotSearchPolicy"/> field
    /// read by forced-turn-boundary legality, <see cref="HotEvaluator.ExtractStage1"/>,
    /// <see cref="HotRouteQuality"/>, and <see cref="HotEconomicUpperBounds"/>.
    /// </summary>
    internal static bool PolicyBoundsEqual(in HotSearchPolicy a, in HotSearchPolicy b)
    {
        if (a.EffectivePotionPolicy != b.EffectivePotionPolicy
            || a.StrategicBossHpRelief != b.StrategicBossHpRelief
            || a.EncounterBossHpRelief != b.EncounterBossHpRelief
            || a.PostCombatRelicHeal != b.PostCombatRelicHeal
            || a.TheftPolicy != b.TheftPolicy
            || a.StartTurnNumber != b.StartTurnNumber
            || a.InitialPlayerHp != b.InitialPlayerHp
            || a.InitialPlayerMaxHp != b.InitialPlayerMaxHp
            || a.BattleHpLostSoFar != b.BattleHpLostSoFar
            || a.BattlePotionsUsedSoFar != b.BattlePotionsUsedSoFar
            || a.ReplacementHpCredit != b.ReplacementHpCredit
            || a.BaseReplacementCreditCenti != b.BaseReplacementCreditCenti
            || a.MinimumRequiredPotionUses != b.MinimumRequiredPotionUses
            || a.ForcedPotionSlotMask != b.ForcedPotionSlotMask
            || a.DisabledPotionSlotMask != b.DisabledPotionSlotMask
            || a.PaidOptionalSlotMask != b.PaidOptionalSlotMask
            || a.PaidHealPotionSlotMask != b.PaidHealPotionSlotMask
            || a.PaidFruitJuiceSlotMask != b.PaidFruitJuiceSlotMask
            || a.PaidEntropicBrewSlotMask != b.PaidEntropicBrewSlotMask
            || a.PaidUnknownGenSlotMask != b.PaidUnknownGenSlotMask
            || a.PaidUnboundedHealSlotMask != b.PaidUnboundedHealSlotMask
            || a.EntropicBrewSlotMask != b.EntropicBrewSlotMask
            || a.RootRegenPotionSlotMask != b.RootRegenPotionSlotMask
            || a.RegenPowerDefId != b.RegenPowerDefId
            || a.ForcedDirectiveCount != b.ForcedDirectiveCount
            || a.ZeroCostOptionalPotionCount != b.ZeroCostOptionalPotionCount
            || a.ZeroCostOptionalSlotMask != b.ZeroCostOptionalSlotMask
            || a.CanGenerateRockAtTurnSetup != b.CanGenerateRockAtTurnSetup
            || a.EmptyRootPotionSlots != b.EmptyRootPotionSlots
            || a.BeltFullAtRoot != b.BeltFullAtRoot
            || a.HasSozu != b.HasSozu
            || a.HasAlchemizeInDeck != b.HasAlchemizeInDeck
            || a.HasNonPotionNonDeathSaveHealOrUnknown != b.HasNonPotionNonDeathSaveHealOrUnknown
            || a.HasForcedOrZeroCostHealOrUnknownPotion != b.HasForcedOrZeroCostHealOrUnknownPotion
            || a.HasRootCombatGeneratedPotion != b.HasRootCombatGeneratedPotion
            || a.HasModifyHealAmountHook != b.HasModifyHealAmountHook
            || a.HasPureGrowthTargets != b.HasPureGrowthTargets
            || a.HasPotentialGrowthUpside != b.HasPotentialGrowthUpside
            || a.CanSubtreeBecomeBounded != b.CanSubtreeBecomeBounded
            || a.HasRelicTargets != b.HasRelicTargets
            || a.HasAnyStrategyTargets != b.HasAnyStrategyTargets
            || a.HasBoundedGrowthTargets != b.HasBoundedGrowthTargets
            || a.HasMeatOnTheBoneTarget != b.HasMeatOnTheBoneTarget
            || a.MaxNonMeatRelicCreditCenti != b.MaxNonMeatRelicCreditCenti
            || a.RelicTargetMask != b.RelicTargetMask
            || a.FeedMaxHpPerKill != b.FeedMaxHpPerKill
            || a.BrightestFlameEffectiveMaxHpLimit != b.BrightestFlameEffectiveMaxHpLimit
            || !SpanEquals(a.NeverPlayCardDefIds, b.NeverPlayCardDefIds)
            || !SpanEquals(a.RequiredCardPlayCounts, b.RequiredCardPlayCounts)
            || a.WaterfallGiantDefId != b.WaterfallGiantDefId
            || a.IgnoreLongTermRewards != b.IgnoreLongTermRewards)
        {
            return false;
        }

        if (!SpanEquals(a.PaidSlotMinSpendCenti, b.PaidSlotMinSpendCenti)
            || !SpanEquals(a.PaidSlotHealKind, b.PaidSlotHealKind)
            || !SpanEquals(a.PaidSlotHealParam, b.PaidSlotHealParam)
            || !SpanEquals(a.PotionCarryHp, b.PotionCarryHp)
            || !SpanEquals(a.RequiredGrowthCounts, b.RequiredGrowthCounts))
        {
            return false;
        }

        if (a.HasRelicTargets)
        {
            HotRelicTargetEntry[] ra = a.RelicTargets ?? [];
            HotRelicTargetEntry[] rb = b.RelicTargets ?? [];
            if (ra.Length != rb.Length)
                return false;
            for (int i = 0; i < ra.Length; i++)
            {
                if (ra[i].Id != rb[i].Id
                    || ra[i].StateSlot != rb[i].StateSlot
                    || ra[i].Period != rb[i].Period
                    || ra[i].Min != rb[i].Min
                    || ra[i].Max != rb[i].Max
                    || ra[i].Priority != rb[i].Priority
                    || ra[i].HpAllowance != rb[i].HpAllowance)
                {
                    return false;
                }
            }
        }

        if (!a.IgnoreLongTermRewards && !GrowthValuesEqual(a.EffectiveGrowthBudgets, b.EffectiveGrowthBudgets))
            return false;

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SpanEquals<T>(T[]? a, T[]? b) where T : IEquatable<T>
    {
        if (ReferenceEquals(a, b))
            return true;
        ReadOnlySpan<T> sa = a;
        ReadOnlySpan<T> sb = b;
        return sa.SequenceEqual(sb);
    }

    private static bool GrowthValuesEqual(in GrowthValues a, in GrowthValues b)
    {
        if (a.HandOfGreed != b.HandOfGreed
            || a.TheHunt != b.TheHunt
            || a.Feed != b.Feed
            || a.Royalties != b.Royalties
            || a.Alchemize != b.Alchemize
            || a.GeneticAlgorithm != b.GeneticAlgorithm
            || a.TheScythe != b.TheScythe
            || a.Goopy != b.Goopy
            || a.ForbiddenGrimoire != b.ForbiddenGrimoire
            || a.MadScience != b.MadScience
            || a.ShowOff != b.ShowOff)
        {
            return false;
        }

        ReadOnlySpan<KeyValuePair<string, int>> ea = a.Extras.Entries;
        ReadOnlySpan<KeyValuePair<string, int>> eb = b.Extras.Entries;
        if (ea.Length != eb.Length)
            return false;
        for (int i = 0; i < ea.Length; i++)
        {
            if (ea[i].Value != eb[i].Value || !string.Equals(ea[i].Key, eb[i].Key, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
