using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Powers;

namespace CombatSolver.HotSearch;

/// <summary>
/// Pure, zero-external-dependency action + choice sequence extracted from <see cref="HotNodeArena"/>
/// before arena reset so subsequent suffix LNS passes can deterministically replay prefixes from T0.
/// </summary>
internal readonly struct HotStepTrace
{
    public readonly HotAction[] Actions;
    public readonly HotChoiceSelection[][] Choices;
    public readonly int FirstTurnBoundaryStepCount;

    public HotStepTrace(HotAction[] actions, HotChoiceSelection[][] choices, int firstTurnBoundaryStepCount = 0)
    {
        Actions = actions;
        Choices = choices;
        FirstTurnBoundaryStepCount = firstTurnBoundaryStepCount;
    }

    public int Length => Actions?.Length ?? 0;
    public bool IsEmpty => Length == 0;

    public static HotStepTrace ExtractFromArena(HotNodeArena nodeArena, int leafNodeId, int startTurnNumber = 0)
    {
        if (leafNodeId < 0)
            return default;

        int[] nodePath = nodeArena.ExtractActionNodePath(leafNodeId);
        if (nodePath.Length == 0)
            return default;

        HotAction[] actions = new HotAction[nodePath.Length];
        HotChoiceSelection[][] choices = new HotChoiceSelection[nodePath.Length][];
        int firstTurnEnd = 0;
        int prevTurn = startTurnNumber;
        for (int i = 0; i < nodePath.Length; i++)
        {
            ref readonly HotSearchNode stepNode = ref nodeArena.GetRef(nodePath[i]);
            actions[i] = stepNode.Action;
            ReadOnlySpan<HotChoiceSelection> stepChoices = nodeArena.GetNodeChoices(in stepNode);
            choices[i] = stepChoices.IsEmpty ? Array.Empty<HotChoiceSelection>() : stepChoices.ToArray();

            if (firstTurnEnd == 0)
            {
                if (prevTurn <= 0)
                    prevTurn = stepNode.Turn;
                bool endedTurn = stepNode.Action.Kind == HotActionKind.EndTurn
                    || (stepNode.Flags & HotNodeFlags.EndedTurn) != 0
                    || stepNode.Turn > prevTurn;
                if (endedTurn)
                    firstTurnEnd = i + 1;
            }
        }

        return new HotStepTrace(actions, choices, firstTurnEnd);
    }

    public static HotStepTrace Concat(in HotStepTrace prefix, int prefixLen, in HotStepTrace suffix)
    {
        int total = prefixLen + suffix.Length;
        HotAction[] actions = new HotAction[total];
        HotChoiceSelection[][] choices = new HotChoiceSelection[total][];

        if (prefixLen > 0)
        {
            Array.Copy(prefix.Actions, 0, actions, 0, prefixLen);
            Array.Copy(prefix.Choices, 0, choices, 0, prefixLen);
        }

        if (suffix.Length > 0)
        {
            Array.Copy(suffix.Actions, 0, actions, prefixLen, suffix.Length);
            Array.Copy(suffix.Choices, 0, choices, prefixLen, suffix.Length);
        }

        int firstTurnEnd = prefix.FirstTurnBoundaryStepCount > 0 && prefix.FirstTurnBoundaryStepCount <= prefixLen
            ? prefix.FirstTurnBoundaryStepCount
            : 0;
        return new HotStepTrace(actions, choices, firstTurnEnd);
    }
}

/// <summary>
/// Replayed checkpoint root state + cumulative T0 ledger used to seed a clean suffix beam pass
/// while preserving the exact original T0 economic baseline.
/// </summary>
internal readonly struct HotSuffixCheckpointSeed
{
    public readonly CombatHotState State;
    public readonly HotColdSidecar? Cold;
    public readonly HotHash128 StateHash;
    public readonly ushort ActionCount;
    public readonly ushort PotionMask;
    public readonly byte PotionCount;
    public readonly byte ExplicitPotionCount;
    public readonly byte OptionalPaidPotionCount;
    public readonly byte AmbergrisCount;
    public readonly int PotionStrategicCost;
    public readonly byte ActionsThisTurn;
    public readonly int PrefixStepCount;
    public readonly int CheckpointTurn;
    public readonly int BoundaryOrdinal; // 1 = T1 end (first turn boundary), 2 = T2 end, ...

    public HotSuffixCheckpointSeed(
        in CombatHotState state,
        HotColdSidecar? cold,
        HotHash128 stateHash,
        ushort actionCount,
        ushort potionMask,
        byte potionCount,
        byte explicitPotionCount,
        byte optionalPaidPotionCount,
        byte ambergrisCount,
        int potionStrategicCost,
        byte actionsThisTurn,
        int prefixStepCount,
        int checkpointTurn,
        int boundaryOrdinal)
    {
        State = state;
        Cold = cold;
        StateHash = stateHash;
        ActionCount = actionCount;
        PotionMask = potionMask;
        PotionCount = potionCount;
        ExplicitPotionCount = explicitPotionCount;
        OptionalPaidPotionCount = optionalPaidPotionCount;
        AmbergrisCount = ambergrisCount;
        PotionStrategicCost = potionStrategicCost;
        ActionsThisTurn = actionsThisTurn;
        PrefixStepCount = prefixStepCount;
        CheckpointTurn = checkpointTurn;
        BoundaryOrdinal = boundaryOrdinal;
    }
}

/// <summary>
/// Pure value-type Turn-1 opening tabu predicate used by Stage 4 Orthogonal Tabu-T1 passes to exclude
/// the incumbent's Turn-1 macro-opening (newly gained player Buff powers, T1 potions, T1 DeckStructSig,
/// and T1 order-invariant StructuralHash) with zero hot-path allocations and 100% DOP determinism.
/// </summary>
internal readonly struct HotTurn1TabuFilter
{
    public readonly ulong TabuStructHash;
    public readonly uint TabuDeckStructSig;
    public readonly ushort TabuPowerDef0;
    public readonly ushort TabuPowerDef1;
    public readonly ushort TabuPotionMask;
    public readonly bool IsActive;

    public HotTurn1TabuFilter(
        ulong tabuStructHash,
        uint tabuDeckStructSig,
        ushort tabuPowerDef0,
        ushort tabuPowerDef1,
        ushort tabuPotionMask)
    {
        TabuStructHash = tabuStructHash;
        TabuDeckStructSig = tabuDeckStructSig;
        TabuPowerDef0 = tabuPowerDef0;
        TabuPowerDef1 = tabuPowerDef1;
        TabuPotionMask = tabuPotionMask;
        IsActive = tabuStructHash != 0UL || tabuDeckStructSig != 0u || tabuPowerDef0 != 0 || tabuPotionMask != 0;
    }

    public static HotTurn1TabuFilter None => default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsStrongTabu(in HotSearchNode node, ReadOnlySpan<byte> packed)
    {
        if (!IsActive)
            return false;
        if (TabuPotionMask != 0 && (node.PotionMask & TabuPotionMask) != 0)
            return true;
        if (TabuPowerDef0 != 0 && PackedHasPlayerPowers(packed, TabuPowerDef0, TabuPowerDef1))
            return true;
        if (TabuDeckStructSig != 0u && node.DeckStructSig == TabuDeckStructSig)
            return true;
        if (TabuStructHash != 0UL)
        {
            ulong sh = node.StructuralHash != 0UL
                ? node.StructuralHash
                : HotHash.ComputeStructuralHash(packed, node.Cold);
            if (sh == TabuStructHash)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsExactTabu(in HotSearchNode node, ReadOnlySpan<byte> packed)
    {
        if (!IsActive)
            return false;
        if (TabuDeckStructSig != 0u && node.DeckStructSig == TabuDeckStructSig)
            return true;
        if (TabuStructHash != 0UL)
        {
            ulong sh = node.StructuralHash != 0UL
                ? node.StructuralHash
                : HotHash.ComputeStructuralHash(packed, node.Cold);
            if (sh == TabuStructHash)
                return true;
        }
        return false;
    }

    private static unsafe bool PackedHasPlayerPowers(ReadOnlySpan<byte> packed, ushort req0, ushort req1)
    {
        if (packed.Length < CombatHotState.FixedCoreSize)
            return false;

        const int OffsetEnemyCount = 213;
        const int OffsetPowerCount = 215;

        ref byte baseRef = ref MemoryMarshal.GetReference(packed);
        int enemyCount = Unsafe.Add(ref baseRef, OffsetEnemyCount);
        int powerCount = Unsafe.Add(ref baseRef, OffsetPowerCount);
        if (powerCount <= 0)
            return false;

        int powerOffset = CombatHotState.FixedCoreSize + enemyCount * sizeof(HotEnemy);
        int powerBytes = powerCount * sizeof(HotPower);
        if (powerOffset + powerBytes > packed.Length)
            return false;

        bool has0 = false;
        bool has1 = req1 == 0;
        for (int i = 0; i < powerCount; i++)
        {
            HotPower p = Unsafe.ReadUnaligned<HotPower>(ref Unsafe.Add(ref baseRef, powerOffset + i * sizeof(HotPower)));
            if (p.OwnerSlot != 0 || p.Amount <= 0)
                continue;
            if (p.PowerDefId == req0)
                has0 = true;
            else if (req1 != 0 && p.PowerDefId == req1)
                has1 = true;
            if (has0 && has1)
                return true;
        }

        return false;
    }
}

/// <summary>
/// Wave 4D deterministic Checkpoint Re-Rooting / Suffix LNS helpers:
/// extracts pure turn-boundary prefixes, reconstructs exact T0-replayed checkpoint states + ledgers,
/// and verifies joined <c>prefix + suffix</c> traces from the original T0 root before promotion.
/// </summary>
internal static class HotSuffixLns
{
    internal const int MaxExtractedBoundaries = 32;

    /// <summary>
    /// Computes a deterministic 64-bit structural fingerprint of the first turn's actions + choices
    /// (up to and including the first <see cref="HotActionKind.EndTurn"/>) to identify distinct opening traces.
    /// Returns 0 when the trace has no Turn-1 end boundary.
    /// </summary>
    public static ulong ComputeFirstTurnPrefixSignature(in HotStepTrace trace, out byte firstTurnExplicitPotions)
    {
        firstTurnExplicitPotions = 0;
        if (trace.IsEmpty)
            return 0UL;

        int endCount = trace.FirstTurnBoundaryStepCount;
        if (endCount <= 0 || endCount > trace.Length)
        {
            for (int i = 0; i < trace.Length; i++)
            {
                if (trace.Actions[i].Kind == HotActionKind.EndTurn)
                {
                    endCount = i + 1;
                    break;
                }
            }
        }

        if (endCount <= 0)
            return 0UL;

        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < endCount; i++)
        {
            HotAction a = trace.Actions[i];
            if (a.Kind == HotActionKind.UsePotion && firstTurnExplicitPotions < byte.MaxValue)
                firstTurnExplicitPotions++;

            hash ^= (ulong)a.Kind;
            hash *= 1099511628211UL;
            hash ^= (uint)(a.SlotOrHandIdx + 128);
            hash *= 1099511628211UL;
            hash ^= (uint)(a.TargetEnemySlot + 128);
            hash *= 1099511628211UL;

            HotChoiceSelection[] ch = trace.Choices[i];
            hash ^= (uint)ch.Length;
            hash *= 1099511628211UL;
            for (int c = 0; c < ch.Length; c++)
            {
                hash ^= ((ulong)ch[c].Kind << 32) | ((ulong)ch[c].CardUidOrIndex << 16) | ch[c].CardDefId;
                hash *= 1099511628211UL;
            }
        }

        return hash == 0UL ? 1UL : hash;
    }

    /// <summary>
    /// Computes a deterministic 64-bit structural fingerprint of the first two turns' actions + choices
    /// (up to and including the 2nd <see cref="HotActionKind.EndTurn"/>, or the 1st if the trace has only one).
    /// Used to retain a distinct winning alternative anchor that diverges at either Turn 1 or Turn 2.
    /// </summary>
    public static ulong ComputeTwoTurnPrefixSignature(in HotStepTrace trace, out byte twoTurnExplicitPotions)
    {
        twoTurnExplicitPotions = 0;
        if (trace.IsEmpty)
            return 0UL;

        int endCount = 0;
        int endTurnsSeen = 0;
        for (int i = 0; i < trace.Length; i++)
        {
            if (trace.Actions[i].Kind == HotActionKind.EndTurn)
            {
                endTurnsSeen++;
                endCount = i + 1;
                if (endTurnsSeen >= 2)
                    break;
            }
        }

        if (endCount <= 0)
            return 0UL;

        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < endCount; i++)
        {
            HotAction a = trace.Actions[i];
            if (a.Kind == HotActionKind.UsePotion && twoTurnExplicitPotions < byte.MaxValue)
                twoTurnExplicitPotions++;

            hash ^= (ulong)a.Kind;
            hash *= 1099511628211UL;
            hash ^= (uint)(a.SlotOrHandIdx + 128);
            hash *= 1099511628211UL;
            hash ^= (uint)(a.TargetEnemySlot + 128);
            hash *= 1099511628211UL;

            HotChoiceSelection[] ch = trace.Choices[i];
            hash ^= (uint)ch.Length;
            hash *= 1099511628211UL;
            for (int c = 0; c < ch.Length; c++)
            {
                hash ^= ((ulong)ch[c].Kind << 32) | ((ulong)ch[c].CardUidOrIndex << 16) | ch[c].CardDefId;
                hash *= 1099511628211UL;
            }
        }

        return hash == 0UL ? 1UL : hash;
    }

    /// <summary>
    /// Deterministically replays <paramref name="trace"/> from original T0 <paramref name="rootBundle"/>
    /// and collects all clean ongoing turn-start checkpoint step counts (after each turn boundary).
    /// Safe for TurnSetup roots and mid-turn roots: returns 0 boundaries if no clean ongoing turn-start exists.
    /// </summary>
    public static int CollectCleanTurnBoundaryStepCounts(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        in HotStepTrace trace,
        Span<int> boundaryStepCountsOut)
    {
        if (trace.IsEmpty || boundaryStepCountsOut.IsEmpty)
            return 0;

        HotRules rules = rootBundle.Rules;
        CombatHotState state = rootBundle.RootState;
        HotColdSidecar? cold = rootBundle.RootCold;
        HotExecScratch scratch = new();

        bool allowPaid = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowFree = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowForced = hotPolicy.HasForcedDirectives;

        byte explicitPotionCount = 0;
        byte actionsThisTurn = 0;
        int written = 0;

        for (int i = 0; i < trace.Length; i++)
        {
            HotStatePacker.CanonicalizeForPack(ref state, ref cold);
            HotParallelExpander.AssignDeterministicCardUids(ref state);

            HotAction action = trace.Actions[i];
            ReadOnlySpan<HotChoiceSelection> choices = trace.Choices[i];
            int turnBefore = state.PlayerTurnNumber;

            if (action.Kind == HotActionKind.UsePotion)
            {
                if (!TryValidateAndClassifyPotion(
                        in state, action.SlotOrHandIdx, rules, rootPotionCosts, in hotPolicy,
                        allowPaid, allowFree, allowForced, explicitPotionCount,
                        out _, out _, out _))
                {
                    return written;
                }
            }

            HotStepResult res = HotCombatEngine.Step(ref state, ref cold, rules, scratch, action, choices);
            if (!res.Executed || res.NeedsChoice)
                return written;

            if (action.Kind == HotActionKind.UsePotion && explicitPotionCount < byte.MaxValue)
                explicitPotionCount++;

            bool isTurnSetup = action.Kind == HotActionKind.TurnSetup;
            bool endedTurn = action.Kind == HotActionKind.EndTurn || state.PlayerTurnNumber > turnBefore;
            actionsThisTurn = (endedTurn || isTurnSetup)
                ? (byte)0
                : (byte)Math.Min(byte.MaxValue, actionsThisTurn + 1);

            bool isCleanOngoingTurnStart = endedTurn
                && state.PlayerTurnNumber > turnBefore
                && actionsThisTurn == 0
                && state.TerminalOutcome == HotCombatOutcome.Ongoing
                && (state.Player.Flags & HotCreatureFlags.Alive) != 0
                && state.Player.CurrentHp > 0
                && !HotCombatEngine.HasPendingTurnSetup(in state);

            if (isCleanOngoingTurnStart)
            {
                boundaryStepCountsOut[written++] = i + 1;
                if (written >= boundaryStepCountsOut.Length)
                    break;
            }
        }

        return written;
    }

    /// <summary>
    /// Reconstructs an exact <see cref="HotSuffixCheckpointSeed"/> by deterministically replaying
    /// <paramref name="prefixStepCount"/> steps of <paramref name="trace"/> from original T0
    /// <paramref name="rootBundle"/>, preserving all original HP/potion/growth/relic/RNG state and ledgers.
    /// </summary>
    public static bool TryReplayPrefixCheckpoint(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        short[] rootPotionCosts,
        in HotStepTrace trace,
        int prefixStepCount,
        int boundaryOrdinal,
        out HotSuffixCheckpointSeed seed)
    {
        seed = default;
        if (prefixStepCount <= 0 || prefixStepCount > trace.Length)
            return false;

        HotRules rules = rootBundle.Rules;
        CombatHotState state = rootBundle.RootState;
        HotColdSidecar? cold = rootBundle.RootCold;
        HotExecScratch scratch = new();

        bool allowPaid = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowFree = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowForced = hotPolicy.HasForcedDirectives;

        ushort actionCount = 0;
        ushort potionMask = 0;
        byte potionCount = 0;
        byte explicitPotionCount = 0;
        byte optionalPaidPotionCount = 0;
        byte ambergrisCount = 0;
        int potionStrategicCost = 0;
        byte actionsThisTurn = 0;

        for (int i = 0; i < prefixStepCount; i++)
        {
            HotStatePacker.CanonicalizeForPack(ref state, ref cold);
            HotParallelExpander.AssignDeterministicCardUids(ref state);

            CombatHotState stateBefore = state;
            int turnBefore = stateBefore.PlayerTurnNumber;
            int beforeFilled = CountFilledPotions(in stateBefore);
            HotAction action = trace.Actions[i];
            ReadOnlySpan<HotChoiceSelection> choices = trace.Choices[i];
            if (action.Kind == HotActionKind.PlayCard
                && (uint)action.SlotOrHandIdx < (uint)stateBefore.HandCount
                && hotPolicy.IsNeverPlayCardDef(stateBefore.Cards[action.SlotOrHandIdx].CardDefId))
            {
                return false;
            }

            byte explicitDelta = 0;
            byte optionalPaidDelta = 0;
            byte ambergrisDelta = 0;
            ushort slotBit = 0;

            if (action.Kind == HotActionKind.UsePotion)
            {
                if (!TryValidateAndClassifyPotion(
                        in stateBefore, action.SlotOrHandIdx, rules, rootPotionCosts, in hotPolicy,
                        allowPaid, allowFree, allowForced, explicitPotionCount,
                        out optionalPaidDelta, out slotBit, out ambergrisDelta))
                {
                    return false;
                }
                explicitDelta = 1;
            }

            HotStepResult res = HotCombatEngine.Step(ref state, ref cold, rules, scratch, action, choices);
            if (!res.Executed || res.NeedsChoice)
                return false;
            if (!hotPolicy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                return false;

            if (action.Kind == HotActionKind.UsePotion)
            {
                int spendCost = HotPotionPolicy.ComputePotionSpendHp(
                    in stateBefore, in state, action.SlotOrHandIdx, rules, rootPotionCosts, in hotPolicy);
                potionStrategicCost += spendCost;
                potionMask |= slotBit;
                explicitPotionCount = (byte)Math.Min(byte.MaxValue, explicitPotionCount + 1);
                optionalPaidPotionCount = (byte)Math.Min(byte.MaxValue, optionalPaidPotionCount + optionalPaidDelta);
                ambergrisCount = (byte)Math.Min(byte.MaxValue, ambergrisCount + ambergrisDelta);
            }

            int afterFilled = CountFilledPotions(in state);
            int totalConsumed = Math.Max(0, beforeFilled - afterFilled);
            byte autoDelta = totalConsumed > explicitDelta ? (byte)(totalConsumed - explicitDelta) : (byte)0;
            potionCount = (byte)Math.Min(byte.MaxValue, potionCount + explicitDelta + autoDelta);

            actionCount = (ushort)Math.Min(ushort.MaxValue, actionCount + 1);
            bool isTurnSetup = action.Kind == HotActionKind.TurnSetup;
            bool endedTurn = action.Kind == HotActionKind.EndTurn || state.PlayerTurnNumber > turnBefore;
            actionsThisTurn = (endedTurn || isTurnSetup)
                ? (byte)0
                : (byte)Math.Min(byte.MaxValue, actionsThisTurn + 1);
        }

        if (actionsThisTurn != 0
            || state.TerminalOutcome != HotCombatOutcome.Ongoing
            || (state.Player.Flags & HotCreatureFlags.Alive) == 0
            || state.Player.CurrentHp <= 0
            || HotCombatEngine.HasPendingTurnSetup(in state))
        {
            return false;
        }

        int packedSize = HotStatePacker.ComputePackedSize(in state);
        byte[] packedBuf = new byte[packedSize];
        int packedLen = HotStatePacker.Pack(ref state, ref cold, packedBuf, canonicalize: true);
        HotHash128 stateHash = HotHash.ComputeHash(packedBuf.AsSpan(0, packedLen), cold);

        seed = new HotSuffixCheckpointSeed(
            in state,
            cold,
            stateHash,
            actionCount,
            potionMask,
            potionCount,
            explicitPotionCount,
            optionalPaidPotionCount,
            ambergrisCount,
            potionStrategicCost,
            actionsThisTurn,
            prefixStepCount,
            state.PlayerTurnNumber,
            boundaryOrdinal);
        return true;
    }

    /// <summary>
    /// Full T0 deterministic replay verification gate for a joined <c>prefix + suffix</c> route:
    /// replays every single action and choice from original <paramref name="rootBundle"/>, verifies
    /// strict execution legality, hard potion constraints, exact economic consistency against the
    /// suffix pass's <paramref name="expectedSuffixKey"/>, and outputs the authoritative T0 <see cref="HotRouteKey"/>.
    /// </summary>
    public static bool TryVerifyJoinedRouteFromRoot(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        in HotStepTrace joinedTrace,
        HotEvalMode evalMode,
        in HotRouteKey expectedSuffixKey,
        out HotRouteKey verifiedKey)
    {
        verifiedKey = default;
        if (joinedTrace.IsEmpty)
            return false;

        HotRules rules = rootBundle.Rules;
        CombatHotState state = rootBundle.RootState;
        HotColdSidecar? cold = rootBundle.RootCold;
        HotExecScratch scratch = new();

        bool allowPaid = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowFree = hotPolicy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        bool allowForced = hotPolicy.HasForcedDirectives;

        ushort actionCount = 0;
        ushort potionMask = 0;
        byte potionCount = 0;
        byte explicitPotionCount = 0;
        byte optionalPaidPotionCount = 0;
        byte ambergrisCount = 0;
        int potionStrategicCost = 0;

        for (int i = 0; i < joinedTrace.Length; i++)
        {
            HotStatePacker.CanonicalizeForPack(ref state, ref cold);
            HotParallelExpander.AssignDeterministicCardUids(ref state);

            CombatHotState stateBefore = state;
            int beforeFilled = CountFilledPotions(in stateBefore);
            HotAction action = joinedTrace.Actions[i];
            ReadOnlySpan<HotChoiceSelection> choices = joinedTrace.Choices[i];
            if (action.Kind == HotActionKind.PlayCard
                && (uint)action.SlotOrHandIdx < (uint)stateBefore.HandCount
                && hotPolicy.IsNeverPlayCardDef(stateBefore.Cards[action.SlotOrHandIdx].CardDefId))
            {
                return false;
            }

            byte explicitDelta = 0;
            byte optionalPaidDelta = 0;
            byte ambergrisDelta = 0;
            ushort slotBit = 0;

            if (action.Kind == HotActionKind.UsePotion)
            {
                if (!TryValidateAndClassifyPotion(
                        in stateBefore, action.SlotOrHandIdx, rules, rootPotionCosts, in hotPolicy,
                        allowPaid, allowFree, allowForced, explicitPotionCount,
                        out optionalPaidDelta, out slotBit, out ambergrisDelta))
                {
                    return false;
                }
                explicitDelta = 1;
            }

            HotStepResult res = HotCombatEngine.Step(ref state, ref cold, rules, scratch, action, choices);
            if (!res.Executed || res.NeedsChoice)
                return false;
            if (!hotPolicy.AllowsBrightestFlame(state.BrightestFlameMaxHpSpent))
                return false;

            if (action.Kind == HotActionKind.UsePotion)
            {
                int spendCost = HotPotionPolicy.ComputePotionSpendHp(
                    in stateBefore, in state, action.SlotOrHandIdx, rules, rootPotionCosts, in hotPolicy);
                potionStrategicCost += spendCost;
                potionMask |= slotBit;
                explicitPotionCount = (byte)Math.Min(byte.MaxValue, explicitPotionCount + 1);
                optionalPaidPotionCount = (byte)Math.Min(byte.MaxValue, optionalPaidPotionCount + optionalPaidDelta);
                ambergrisCount = (byte)Math.Min(byte.MaxValue, ambergrisCount + ambergrisDelta);
            }

            int afterFilled = CountFilledPotions(in state);
            int totalConsumed = Math.Max(0, beforeFilled - afterFilled);
            byte autoDelta = totalConsumed > explicitDelta ? (byte)(totalConsumed - explicitDelta) : (byte)0;
            potionCount = (byte)Math.Min(byte.MaxValue, potionCount + explicitDelta + autoDelta);
            actionCount = (ushort)Math.Min(ushort.MaxValue, actionCount + 1);
        }

        HotFastSummary summary = HotEvaluator.ExtractStage1(in state, in hotPolicy);
        int netPotionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            potionStrategicCost, optionalPaidPotionCount, in hotPolicy);
        HotEvaluator.EvaluateState(
            in state,
            cold,
            rules,
            in hotPolicy,
            in evalLookup,
            in summary,
            netPotionCostCenti,
            actionCount,
            evalMode,
            out HotEvalFeatures eval);

        HotNodeFlags flags = HotNodeFlags.None;
        if (summary.Outcome != HotCombatOutcome.Ongoing)
            flags |= HotNodeFlags.IsTerminal;
        if (summary.DeathSaveUseCount > 0)
            flags |= HotNodeFlags.HasDeathSave;
        if (summary.ForfeitsGold)
            flags |= HotNodeFlags.ForfeitsGold;
        if (eval.HasTheftEscaped || summary.ForfeitsGold)
            flags |= HotNodeFlags.TheftEscaped;
        if (summary.AllGrowthTargetsSatisfied)
            flags |= HotNodeFlags.AllGrowthTargetsSatisfied;
        if (summary.AllRelicTargetsSatisfied)
            flags |= HotNodeFlags.AllRelicTargetsSatisfied;

        HotSearchNode finalNode = new()
        {
            Score = eval.Score,
            HpLost = summary.HpLost,
            HpRecovered = summary.HpRecovered,
            PlayerHp = summary.PlayerHp,
            EnemyHp = summary.EnemyHpSum,
            PlayerMaxHpDelta = (short)Math.Clamp(hotPolicy.InitialPlayerMaxHp - summary.PlayerMaxHp, short.MinValue, short.MaxValue),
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
            CardPlayTargetsActive = hotPolicy.HasCardPlayTargets,
            PotionStrategicCost = potionStrategicCost,
            DeathSaveHpRestored = (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
            PotionMask = potionMask,
            ActionCount = actionCount,
            GrowthRewardCount = (ushort)Math.Clamp(summary.GrowthRewardCount, 0, ushort.MaxValue),
            Flags = flags,
            PotionCount = potionCount,
            ExplicitPotionCount = explicitPotionCount,
            OptionalPaidPotionCount = optionalPaidPotionCount,
            AmbergrisCount = ambergrisCount,
            AlchemizeCount = summary.AlchemizeCount,
            EmptyPotionSlots = summary.EmptyPotionSlots,
            Turn = (byte)Math.Clamp(summary.Turn, 0, byte.MaxValue),
            AliveEnemyCount = summary.AliveEnemyCount,
            RevivingEnemyCount = summary.RevivingEnemyCount,
            DeathSaveUseCount = summary.DeathSaveUseCount,
            Outcome = summary.Outcome,
        };

        verifiedKey = HotRouteQuality.Capture(in finalNode, in hotPolicy);

        if (!HotPotionPolicy.SatisfiesHardConstraints(in verifiedKey, in hotPolicy))
            return false;

        // Verify exact economic parity between the checkpoint-rooted suffix key and full T0 replay.
        return verifiedKey.Won == expectedSuffixKey.Won
            && verifiedKey.Survives == expectedSuffixKey.Survives
            && verifiedKey.DeathSaveUseCount == expectedSuffixKey.DeathSaveUseCount
            && verifiedKey.NetPersistentHpDeltaCenti == expectedSuffixKey.NetPersistentHpDeltaCenti
            && verifiedKey.NetPotionOpportunityCostCenti == expectedSuffixKey.NetPotionOpportunityCostCenti
            && verifiedKey.ProjectedBattleHpLost == expectedSuffixKey.ProjectedBattleHpLost
            && verifiedKey.ProjectedBattlePotionCount == expectedSuffixKey.ProjectedBattlePotionCount
            && verifiedKey.PotionMask == expectedSuffixKey.PotionMask
            && verifiedKey.OptionalPaidPotionCount == expectedSuffixKey.OptionalPaidPotionCount
            && verifiedKey.ExplicitPotionCount == expectedSuffixKey.ExplicitPotionCount
            && verifiedKey.CombatEndedTurn == expectedSuffixKey.CombatEndedTurn
            && verifiedKey.OutstandingStolen == expectedSuffixKey.OutstandingStolen
            && verifiedKey.ForfeitsGold == expectedSuffixKey.ForfeitsGold
            && verifiedKey.AllCardPlayTargetsSatisfied == expectedSuffixKey.AllCardPlayTargetsSatisfied
            && verifiedKey.CardPlayTargetSum == expectedSuffixKey.CardPlayTargetSum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryValidateAndClassifyPotion(
        in CombatHotState stateBefore,
        int slot,
        HotRules rules,
        short[] rootPotionCosts,
        in HotSearchPolicy hotPolicy,
        bool allowPaid,
        bool allowFree,
        bool allowForced,
        byte currentExplicitPotionCount,
        out byte optionalPaidDelta,
        out ushort slotBit,
        out byte ambergrisDelta)
    {
        optionalPaidDelta = 0;
        slotBit = 0;
        ambergrisDelta = 0;

        if ((uint)slot >= (uint)stateBefore.PotionSlotCount || (uint)slot >= HotLimits.MaxPotions)
            return false;
        ushort pDefId = stateBefore.Potions[slot];
        if (!HotPotionPolicy.TryClassifyPotionUseForPass(
                in stateBefore,
                slot,
                pDefId,
                rules,
                rootPotionCosts,
                in hotPolicy,
                allowPaid,
                allowFree,
                allowForced,
                currentExplicitPotionCount,
                maxPotionUses: -1,
                out _,
                out _,
                out _,
                out optionalPaidDelta,
                out slotBit))
        {
            return false;
        }

        ambergrisDelta = HotPotionPolicy.ResolvePotionId(rules.Potions[pDefId]) == HotCustomPotionId.Ambergris
            ? (byte)1
            : (byte)0;
        return true;
    }

    public static bool TryBuildTurn1TabuFilter(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        in HotStepTrace incumbentTrace,
        out HotTurn1TabuFilter filter)
    {
        filter = default;
        if (incumbentTrace.IsEmpty)
            return false;

        Span<int> boundaries = stackalloc int[2];
        int boundaryCount = CollectCleanTurnBoundaryStepCounts(
            rootBundle, in hotPolicy, rootPotionCosts, in incumbentTrace, boundaries);
        if (boundaryCount < 1)
            return false;

        if (!TryReplayPrefixCheckpoint(
                rootBundle, in hotPolicy, rootPotionCosts, in incumbentTrace, boundaries[0], boundaryOrdinal: 1,
                out HotSuffixCheckpointSeed t1Seed))
        {
            return false;
        }

        CombatHotState t1State = t1Seed.State;
        HotColdSidecar? t1Cold = t1Seed.Cold;
        int packedSize = HotStatePacker.ComputePackedSize(in t1State);
        byte[] packBuf = ArrayPool<byte>.Shared.Rent(packedSize);
        ulong structHash;
        try
        {
            int written = HotStatePacker.Pack(ref t1State, ref t1Cold, packBuf.AsSpan(0, packedSize), canonicalize: true);
            structHash = HotHash.ComputeStructuralHash(packBuf.AsSpan(0, written), t1Cold);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packBuf, clearArray: false);
        }

        HotFastSummary t1Summary = HotEvaluator.ExtractStage1(in t1State, in hotPolicy);
        int netPotCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
            t1Seed.PotionStrategicCost, t1Seed.OptionalPaidPotionCount, in hotPolicy);
        HotEvaluator.EvaluateState(
            in t1State,
            t1Cold,
            rootBundle.Rules,
            in hotPolicy,
            in evalLookup,
            in t1Summary,
            netPotCenti,
            t1Seed.ActionCount,
            HotEvalMode.Balanced,
            out HotEvalFeatures t1Eval,
            computeStructSigs: true);

        // Identify up to 2 newly-gained Player Buff PowerDefIds (present at T1 end, absent at T0 root),
        // deterministically ordered by SetupWeight DESC, PowerDefId ASC.
        HotRules rules = rootBundle.Rules;
        CombatHotState rootState = rootBundle.RootState;
        ushort bestDef0 = 0, bestDef1 = 0;
        int bestW0 = int.MinValue, bestW1 = int.MinValue;

        int t1PowCount = Math.Min((int)t1State.PowerCount, HotLimits.MaxPowers);
        int rootPowCount = Math.Min((int)rootState.PowerCount, HotLimits.MaxPowers);
        for (int i = 0; i < t1PowCount; i++)
        {
            HotPower p = t1State.Powers[i];
            if (p.OwnerSlot != 0 || p.Amount <= 0 || p.PowerDefId == 0 || p.PowerDefId >= rules.Powers.Length)
                continue;
            HotPowerDef pDef = rules.Powers[p.PowerDefId];
            if (pDef.Type != PowerType.Buff)
                continue;

            bool presentAtRoot = false;
            for (int r = 0; r < rootPowCount; r++)
            {
                HotPower rp = rootState.Powers[r];
                if (rp.OwnerSlot == 0 && rp.PowerDefId == p.PowerDefId && rp.Amount > 0)
                {
                    presentAtRoot = true;
                    break;
                }
            }
            if (presentAtRoot)
                continue;
            if (p.PowerDefId == bestDef0 || p.PowerDefId == bestDef1)
                continue;

            int w = pDef.SetupWeight;
            if (bestDef0 == 0 || w > bestW0 || (w == bestW0 && p.PowerDefId < bestDef0))
            {
                bestDef1 = bestDef0;
                bestW1 = bestW0;
                bestDef0 = p.PowerDefId;
                bestW0 = w;
            }
            else if (bestDef1 == 0 || w > bestW1 || (w == bestW1 && p.PowerDefId < bestDef1))
            {
                bestDef1 = p.PowerDefId;
                bestW1 = w;
            }
        }

        filter = new HotTurn1TabuFilter(structHash, t1Eval.DeckStructSig, bestDef0, bestDef1, t1Seed.PotionMask);
        return filter.IsActive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountFilledPotions(in CombatHotState s)
    {
        int count = 0;
        int limit = Math.Min((int)s.PotionSlotCount, HotLimits.MaxPotions);
        for (int i = 0; i < limit; i++)
        {
            if (s.Potions[i] != 0)
                count++;
        }
        return count;
    }
}
