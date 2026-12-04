using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CombatSolver.HotSearch;

/// <summary>
/// Zero-LINQ, zero-allocation single-tree domain-agnostic MAP-Elites beam retention:
/// - Deterministic counting-sort bucketing by <c>PotionCount</c> (<c>0, 1, 2, 3+</c>) with turn-aware
///   Phase-B reserves and non-starving potion-signature diversity;
/// - Deterministic SplitMix64 tactical-signature clone cap (anti-permutation-clone collapse: max 2 clones/sig
///   at turn boundaries, 3 mid-turn across Pass 1 niches/Pareto, with uncapped PrimaryScore Pass 2 spillover);
/// - 5 orthogonal domain-agnostic behavioral niches:
///   (1) Primary / Rollout-Blended Value (>=34% guaranteed even with PureRollout / ChoiceLookahead active),
///   (2) Survival / HP Preservation (~14-16%: min EffectiveNetHpLoss, max PlayerHp + EffectiveDefense, with
///       optional <see cref="AllowDeathSaveRescue"/> ordering during defeat-rescue passes),
///   (3) Tempo / Kill Speed (~11-13%: min Alive+Reviving, min EnemyHp),
///   (4) Generic Persistent Board Investment + SetupScore (~14-16%: 16_000*BoardInvestment + 18_000*SetupScore),
///   (5) Combo/Optionality + True Full-Pool Pareto (mid-turn Combo >=10% PlayableHandCount+Energy readiness, and
///       Pareto scanning the union of top-32 candidates from EACH niche rather than only Top-128 by raw Score).
/// 100% deterministic across DOP=1 and DOP=N.
/// </summary>
internal sealed class HotBeamRetention : IDisposable
{
    public const int MaxActionsPerTurn = 64;
    public const int MaxPotionBuckets = 4; // 0, 1, 2, 3+
    private const int PerNicheParetoTopK = 32;
    private const int NicheSlotCount = 7; // 0=Primary, 1=Survival, 2=Tempo, 3=BoardInvestment, 4=Optionality, 5=PureRollout, 6=Strategy
    private const int MaxDistinctPotionSignatures = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct PrimarySortKey
    {
        public long Score;
        public int NodeId;
        public ushort Rank;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TopKHeapEntry
    {
        public ulong Key;
        public int Idx;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParetoDomKey
    {
        public long Primary;
        public int NetLossCenti;
        public int PlayerHp;
        public int EnemyHp;
        public int SetupScore;
        public int BoardInvestment;
        public int MaxDarkEvoke;
        public int TotalPoisonAndDoom;
        public int PotionStrategicCost;
        public int PotionInventoryCreditHp;
        public ushort SearchRank;
        public ushort RemEnemies;
        public short EffectiveDefense;
        public short OptionalityScore;
        public byte DeathSaveUseCount;
        public byte PlayableHandCount;
        public byte OptionalPaidPotionCount;
        public byte Pad;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ParetoDomKey Create(in HotSearchNode n, ushort rank, int netLossCenti, long primary)
            => new()
            {
                Primary = primary,
                NetLossCenti = netLossCenti,
                PlayerHp = n.PlayerHp,
                EnemyHp = n.EnemyHp,
                SetupScore = n.SetupScore,
                BoardInvestment = n.BoardInvestment,
                MaxDarkEvoke = n.MaxDarkEvoke,
                TotalPoisonAndDoom = n.TotalPoisonAndDoom,
                PotionStrategicCost = n.PotionStrategicCost,
                PotionInventoryCreditHp = n.PotionInventoryCreditHp,
                SearchRank = rank,
                RemEnemies = (ushort)(n.AliveEnemyCount + n.RevivingEnemyCount),
                EffectiveDefense = n.EffectiveDefense,
                OptionalityScore = n.OptionalityScore,
                DeathSaveUseCount = n.DeathSaveUseCount,
                PlayableHandCount = n.PlayableHandCount,
                OptionalPaidPotionCount = n.OptionalPaidPotionCount,
                Pad = 0,
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool DominatesSimple(in ParetoDomKey c)
        {
            if (Primary < c.Primary
                || EnemyHp > c.EnemyHp
                || NetLossCenti > c.NetLossCenti
                || EffectiveDefense < c.EffectiveDefense
                || BoardInvestment < c.BoardInvestment
                || SetupScore < c.SetupScore
                || PlayerHp < c.PlayerHp
                || OptionalityScore < c.OptionalityScore
                || PlayableHandCount < c.PlayableHandCount
                || RemEnemies > c.RemEnemies
                || SearchRank < c.SearchRank
                || DeathSaveUseCount > c.DeathSaveUseCount
                || MaxDarkEvoke < c.MaxDarkEvoke
                || TotalPoisonAndDoom < c.TotalPoisonAndDoom
                || OptionalPaidPotionCount > c.OptionalPaidPotionCount
                || PotionStrategicCost > c.PotionStrategicCost
                || PotionInventoryCreditHp < c.PotionInventoryCreditHp)
            {
                return false;
            }

            return Primary > c.Primary
                || EnemyHp < c.EnemyHp
                || NetLossCenti < c.NetLossCenti
                || EffectiveDefense > c.EffectiveDefense
                || BoardInvestment > c.BoardInvestment
                || SetupScore > c.SetupScore
                || PlayerHp > c.PlayerHp
                || OptionalityScore > c.OptionalityScore
                || PlayableHandCount > c.PlayableHandCount
                || RemEnemies < c.RemEnemies
                || DeathSaveUseCount < c.DeathSaveUseCount
                || MaxDarkEvoke > c.MaxDarkEvoke
                || TotalPoisonAndDoom > c.TotalPoisonAndDoom
                || OptionalPaidPotionCount < c.OptionalPaidPotionCount
                || PotionInventoryCreditHp > c.PotionInventoryCreditHp
                || PotionStrategicCost < c.PotionStrategicCost;
        }
    }

    private int[] _bucketBuffer;
    private int[] _selectedLocalIndices;
    private int[] _tailOrder;
    private PrimarySortKey[] _sortKeys;
    private TopKHeapEntry[] _heapEntries;
    private ulong[] _survKeys;
    private ulong[] _tempoKeys;
    private ulong[] _investKeys;
    private ulong[] _optKeys;
    private ulong[] _auxKeys;
    private ParetoDomKey[] _selDom;
    private readonly ParetoDomKey[] _poolDom = new ParetoDomKey[NicheSlotCount * PerNicheParetoTopK];
    private byte[] _selectedMarks;
    private ulong[] _nodeSigs;
    private ulong[] _nodeFineSigs;
    private ulong[] _nodeStructHashes;
    private ulong[] _sigKeys;
    private byte[] _sigCounts;
    private ulong[] _sigFirstStruct;
    private ulong[] _sigSecondStruct;
    private ulong[] _fineSigKeys;
    private byte[] _fineSigCounts;
    private ulong[] _heapSigKeys;
    private byte[] _heapSigCounts;
    private int[] _heapSigWorstIdx;
    private HotSearchWorkers? _workers;
    private int _workerDop = 1;
    private readonly Action<int> _bucketCountWorker;
    private readonly Action<int> _sortKeyWorker;
    private readonly Action<int> _gatherWorker;
    private readonly int[] _workerBucketCounts = new int[HotSearchConstants.MaximumSearchMaxDegreeOfParallelism * MaxPotionBuckets];
    private readonly byte[] _workerGatherFlags = new byte[HotSearchConstants.MaximumSearchMaxDegreeOfParallelism * 4];
    private HotNodeArena _jobArena = null!;
    private int[] _jobSourceIds = null!;
    private int _jobSourceOffset;
    private int _jobCount;
    private int _jobWorkers;
    private bool _jobUseRolloutScores;
    private bool _jobPreserveTheft;
    private bool _jobUseTwoLevel;
    private bool _jobIsTurnBoundary;
    private bool _jobHasPureGrowth;
    private bool _jobHasRelic;
    private bool _jobHasAnyStrategy;
    private HpEvalContext _jobHpCtx;
    private int _capacity;
    private int _sigCapacity;
    private bool _disposed;

    internal void AttachWorkers(HotSearchWorkers? workers, int dop)
    {
        _workers = workers;
        _workerDop = workers == null ? 1 : Math.Clamp(dop, 1, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism);
    }

    /// <summary>
    /// When <c>true</c> alongside <c>preferPotionBuckets: true</c> in <see cref="PruneLayer"/> (Phase B when
    /// Phase A found no clean zero-potion survival), lowers the turn-aware <c>0</c>-potion reserve from
    /// <c>30%</c> to <c>25%</c> on <c>turnLayer &lt;= 1</c> and from <c>26%</c> to <c>25%</c> on <c>turnLayer &gt;= 2</c>,
    /// never collapsing below the <c>25%</c> Bucket 0 survival floor so delayed-potion lines survive.
    /// </summary>
    public bool RelaxZeroPotionReserve { get; set; }

    /// <summary>
    /// Optional minimum percentage (<c>0..60</c>) of beam width protected for Bucket 0 (0 optional paid potions)
    /// during <c>preferPotionBuckets: true</c> passes when no forced potion directives require immediate spending.
    /// When <c>&gt; 0</c>, acts as a survival floor across all turns (<c>turnLayer &gt;= 0</c>) so late-turn
    /// T2-T6 hold-potion trajectories survive Turn 1 pruning.
    /// </summary>
    public int MinZeroPotionReservePercent { get; set; }

    /// <summary>
    /// When enabled, Pareto pruning within the rescue cohort keeps different death-save counts separate.
    /// Both cohorts retain their own quota and order by death-save use.
    /// </summary>
    public bool AllowDeathSaveRescue { get; set; }

    /// <summary>
    /// Enables Wave 5 two-level structural signature retention (<c>EnemyDistSig + DeckStructSig</c> under a
    /// bounded coarse-signature umbrella, with relaxed <c>BoundaryShortlist</c> clone allowance) and turn-aware
    /// Floor+Merit potion bucketing. Left <c>false</c> on Stage 1–3 and baseline/4A/4D Stage 4 passes so proven
    /// routes remain bit-exact with zero overhead.
    /// </summary>
    public bool EnableEnhancedSigAndBuckets { get; set; }

    public HotBeamRetention(int initialCapacity = 4096)
    {
        _bucketCountWorker = BucketCountWorker;
        _sortKeyWorker = SortKeyWorker;
        _gatherWorker = GatherWorker;
        int cap = Math.Max(64, initialCapacity);
        _capacity = cap;
        _bucketBuffer = ArrayPool<int>.Shared.Rent(cap);
        _selectedLocalIndices = ArrayPool<int>.Shared.Rent(cap);
        _tailOrder = ArrayPool<int>.Shared.Rent(cap);
        _sortKeys = ArrayPool<PrimarySortKey>.Shared.Rent(cap);
        _heapEntries = ArrayPool<TopKHeapEntry>.Shared.Rent(cap);
        _survKeys = ArrayPool<ulong>.Shared.Rent(cap);
        _tempoKeys = ArrayPool<ulong>.Shared.Rent(cap);
        _investKeys = ArrayPool<ulong>.Shared.Rent(cap);
        _optKeys = ArrayPool<ulong>.Shared.Rent(cap);
        _auxKeys = ArrayPool<ulong>.Shared.Rent(cap);
        _selDom = ArrayPool<ParetoDomKey>.Shared.Rent(cap);
        _selectedMarks = ArrayPool<byte>.Shared.Rent(cap);
        _nodeSigs = ArrayPool<ulong>.Shared.Rent(cap);
        _nodeFineSigs = ArrayPool<ulong>.Shared.Rent(cap);
        _nodeStructHashes = ArrayPool<ulong>.Shared.Rent(cap);

        int sigCap = ComputeSigTableSize(Math.Min(cap, 2048));
        _sigCapacity = sigCap;
        _sigKeys = ArrayPool<ulong>.Shared.Rent(sigCap);
        _sigCounts = ArrayPool<byte>.Shared.Rent(sigCap);
        _sigFirstStruct = ArrayPool<ulong>.Shared.Rent(sigCap);
        _sigSecondStruct = ArrayPool<ulong>.Shared.Rent(sigCap);
        _fineSigKeys = ArrayPool<ulong>.Shared.Rent(sigCap);
        _fineSigCounts = ArrayPool<byte>.Shared.Rent(sigCap);
        _heapSigKeys = ArrayPool<ulong>.Shared.Rent(sigCap);
        _heapSigCounts = ArrayPool<byte>.Shared.Rent(sigCap);
        _heapSigWorstIdx = ArrayPool<int>.Shared.Rent(sigCap);
    }

    /// <summary>
    /// Prunes <paramref name="candidates"/> into <paramref name="output"/> up to <paramref name="beamWidth"/>.
    /// Guarantees deterministic ordering independent of worker thread scheduling.
    /// When <paramref name="useRolloutScores"/> is <c>true</c> (Stage 8C turn-boundary rollout prune),
    /// Primary ranking uses <see cref="HotSearchNode.EffectiveTurnBoundaryScore"/>, protects a pure
    /// top-<see cref="HotSearchNode.RolloutScore"/> slice inside Niche 1, and feeds rollout leaders into
    /// full-pool Pareto.
    /// </summary>
    public bool BaseScoreOnly { get; set; }

    public int PruneLayer(
        ReadOnlySpan<int> candidates,
        HotNodeArena arena,
        int beamWidth,
        Span<int> output,
        bool isTurnBoundary = true,
        bool preferPotionBuckets = false,
        bool useRolloutScores = false,
        int turnLayer = 0,
        bool allowDeathSaveRescue = false)
    {
        HotSearchPolicy defaultPolicy = default;
        return PruneLayer(
            candidates,
            arena,
            beamWidth,
            output,
            in defaultPolicy,
            isTurnBoundary,
            preferPotionBuckets,
            useRolloutScores,
            turnLayer,
            allowDeathSaveRescue);
    }

    public int PruneLayer(
        ReadOnlySpan<int> candidates,
        HotNodeArena arena,
        int beamWidth,
        Span<int> output,
        in HotSearchPolicy policy,
        bool isTurnBoundary = true,
        bool preferPotionBuckets = false,
        bool useRolloutScores = false,
        int turnLayer = 0,
        bool allowDeathSaveRescue = false,
        bool protectBossOffense = false,
        bool isPreRolloutShortlist = false)
    {
        int n = candidates.Length;
        if (n == 0 || beamWidth <= 0)
            return 0;

        int limit = Math.Min(beamWidth, output.Length);
        if (limit <= 0)
            return 0;

        if (n <= limit)
        {
            candidates.CopyTo(output);
            if (BaseScoreOnly)
                IntroSort(output[..n], new BaseScoreNodeComparer(arena));
            else
                SortByPrimaryScoreDeterministic(output[..n], arena, useRolloutScores, policy.TheftPolicy == SolverTheftPolicy.PreserveResources);
            return n;
        }

        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        EnsureCapacity(Math.Max(n, limit + PerNicheParetoTopK), limit);

        // 1. Single-pass fused bucketing + PrimarySortKey extraction + death-save presence scan.
        // Cache each candidate's bucket byte in _selectedMarks (idle until SelectFromBucket) to avoid a second arena lookup.
        Span<int> bucketCounts = stackalloc int[MaxPotionBuckets];
        bucketCounts.Clear();
        Span<byte> candBuckets = _selectedMarks.AsSpan(0, n);
        bool anyDeathSave = false;
        if (_workers != null && _workerDop > 1 && n >= 512)
        {
            candidates.CopyTo(_tailOrder.AsSpan(0, n));
            int wCount = Math.Min(_workerDop, n >> 7);
            _jobArena = arena;
            _jobSourceIds = _tailOrder;
            _jobCount = n;
            _jobWorkers = wCount;
            _jobUseRolloutScores = useRolloutScores;
            _jobPreserveTheft = preserveTheft;
            _workers.Run(wCount, _bucketCountWorker);
            for (int w = 0; w < wCount; w++)
            {
                int wBase = w * MaxPotionBuckets;
                bucketCounts[0] += _workerBucketCounts[wBase];
                bucketCounts[1] += _workerBucketCounts[wBase + 1];
                bucketCounts[2] += _workerBucketCounts[wBase + 2];
                bucketCounts[3] += _workerBucketCounts[wBase + 3];
                if (_workerGatherFlags[w * 4] != 0)
                    anyDeathSave = true;
            }
        }
        else
        {
            PrimarySortKey[] sortKeysArr = _sortKeys;
            for (int i = 0; i < n; i++)
            {
                int id = candidates[i];
                ref readonly HotSearchNode node = ref arena.GetRef(id);
                int b = ComputePotionBucketIndex(in node);
                candBuckets[i] = (byte)b;
                bucketCounts[b]++;
                if (node.DeathSaveUseCount != 0)
                    anyDeathSave = true;
                sortKeysArr[i] = new PrimarySortKey
                {
                    Score = PrimaryScore(in node, useRolloutScores),
                    NodeId = id,
                    Rank = node.SearchRank(useRolloutScores, preserveTheft),
                };
            }
        }

        Span<int> bucketStarts = stackalloc int[MaxPotionBuckets];
        Span<int> bucketWrite = stackalloc int[MaxPotionBuckets];
        int activeBuckets = 0;
        int offset = 0;
        for (int b = 0; b < MaxPotionBuckets; b++)
        {
            bucketStarts[b] = offset;
            bucketWrite[b] = offset;
            offset += bucketCounts[b];
            if (bucketCounts[b] > 0)
                activeBuckets++;
        }

        bool singleBucketSortKeysReady = activeBuckets == 1 && !anyDeathSave;
        if (activeBuckets == 1)
        {
            candidates.CopyTo(_bucketBuffer.AsSpan(0, n));
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                int b = candBuckets[i];
                _bucketBuffer[bucketWrite[b]++] = candidates[i];
            }
        }

        // 2. Allocate beam width quotas across active potion buckets:
        //    - On T1-T2 (turnLayer <= 1) or RelaxZeroPotionReserve paid passes, lock Bucket 0 at its baseline
        //      reserve so early unpaid static scores never starve T1-T2 potion lines (PB-052 / PB-075 / PB-086),
        //      and apply 70%-floor + 30%-merit ONLY across active paid buckets (1..3+) so strong 1-potion lines
        //      (PB-085 / PB-097) are never crowded out by weak 2/3-potion branches.
        //    - On T3+ (turnLayer >= 2, !RelaxZeroPotionReserve) or !preferPotionBuckets, apply protected floors
        //      (bkt0 >= 25% floor, bkt1+ >= 65% of baseline) + global PrimaryScore 4-way merit merge so strong
        //      delayed-potion / zero-potion lines (PB-002 / PB-120) do not starve at a rigid 26% cap.
        bool hasForcedDirectives = policy.ForcedDirectiveCount > 0;
        Span<int> bucketQuotas = stackalloc int[MaxPotionBuckets];
        AllocateBucketQuotas(
            bucketCounts,
            activeBuckets,
            limit,
            preferPotionBuckets,
            RelaxZeroPotionReserve,
            MinZeroPotionReservePercent,
            hasForcedDirectives: hasForcedDirectives,
            turnLayer,
            bucketQuotas);

        bool lockBucketZeroForMerit = preferPotionBuckets && (turnLayer <= 1 || RelaxZeroPotionReserve);
        int meritStartBucket = lockBucketZeroForMerit ? 1 : 0;
        int meritActiveBuckets = 0;
        for (int b = meritStartBucket; b < MaxPotionBuckets; b++)
        {
            if (bucketCounts[b] > 0)
                meritActiveBuckets++;
        }

        bool useGlobalMeritBuckets = EnableEnhancedSigAndBuckets
            && meritActiveBuckets > 1
            && !hasForcedDirectives
            && limit > activeBuckets * 2;
        if (useGlobalMeritBuckets)
        {
            for (int b = meritStartBucket; b < MaxPotionBuckets; b++)
            {
                int c = bucketCounts[b];
                if (c > 1)
                    SortByPrimaryScoreDeterministic(_bucketBuffer.AsSpan(bucketStarts[b], c), arena, useRolloutScores, preserveTheft, _bucketBuffer, bucketStarts[b]);
            }

            Span<int> baseQuotas = stackalloc int[MaxPotionBuckets];
            bucketQuotas.CopyTo(baseQuotas);

            int floorSum = lockBucketZeroForMerit ? bucketQuotas[0] : 0;
            int paidFloorPct = lockBucketZeroForMerit ? 70 : 65;
            for (int b = meritStartBucket; b < MaxPotionBuckets; b++)
            {
                int c = bucketCounts[b];
                if (c == 0)
                {
                    bucketQuotas[b] = 0;
                    continue;
                }

                int floorTarget;
                if (b == 0)
                {
                    if (preferPotionBuckets)
                    {
                        int floorPct0 = Math.Clamp(Math.Max(25, MinZeroPotionReservePercent), 25, 60);
                        int pctTarget = Math.Max(1, (limit * floorPct0 + 99) / 100);
                        floorTarget = Math.Min(baseQuotas[0], pctTarget);
                    }
                    else
                    {
                        floorTarget = Math.Max(1, (baseQuotas[0] * 70) / 100);
                    }
                }
                else
                {
                    floorTarget = Math.Max(1, (baseQuotas[b] * paidFloorPct) / 100);
                }

                int take = Math.Min(c, floorTarget);
                bucketQuotas[b] = take;
                floorSum += take;
            }

            while (floorSum > limit)
            {
                int maxB = -1;
                for (int b = meritStartBucket; b < MaxPotionBuckets; b++)
                {
                    if (bucketQuotas[b] > 1 && (maxB < 0 || bucketQuotas[b] > bucketQuotas[maxB]))
                        maxB = b;
                }
                if (maxB < 0)
                    break;
                bucketQuotas[maxB]--;
                floorSum--;
            }

            int meritRemaining = limit - floorSum;
            PrimaryScoreNodeComparer meritComparer = new(arena, useRolloutScores, preserveTheft);
            while (meritRemaining > 0)
            {
                int bestB = -1;
                int bestNodeId = -1;
                for (int b = meritStartBucket; b < MaxPotionBuckets; b++)
                {
                    int q = bucketQuotas[b];
                    if (q >= bucketCounts[b])
                        continue;
                    int candId = _bucketBuffer[bucketStarts[b] + q];
                    if (bestB < 0 || meritComparer.Compare(candId, bestNodeId) < 0)
                    {
                        bestB = b;
                        bestNodeId = candId;
                    }
                }
                if (bestB < 0)
                    break;
                bucketQuotas[bestB]++;
                meritRemaining--;
            }
        }

        // 3. Select diverse MAP-Elites survivors inside each bucket into output.
        int totalSelected = 0;
        for (int b = 0; b < MaxPotionBuckets; b++)
        {
            int count = bucketCounts[b];
            int quota = bucketQuotas[b];
            if (count == 0 || quota <= 0)
                continue;

            Span<int> slice = _bucketBuffer.AsSpan(bucketStarts[b], count);
            int cleanCount = anyDeathSave ? PartitionDeathSaveCandidates(slice, arena) : count;
            bool subSlicesSorted = useGlobalMeritBuckets && b >= meritStartBucket && (cleanCount == count || cleanCount == 0);
            int cleanQuota = Math.Min(cleanCount, (quota * 3 + 3) / 4);
            int rescueQuota = Math.Min(count - cleanCount, quota - cleanQuota);
            cleanQuota += Math.Min(cleanCount - cleanQuota, quota - cleanQuota - rescueQuota);
            if (cleanQuota > 0)
                totalSelected += SelectFromBucket(slice[..cleanCount], bucketStarts[b], arena, cleanQuota, b, in policy,
                    isTurnBoundary, preferPotionBuckets, useRolloutScores, false, protectBossOffense,
                    isPreRolloutShortlist, subSlicesSorted, singleBucketSortKeysReady && !subSlicesSorted, output[totalSelected..]);
            if (rescueQuota > 0)
                totalSelected += SelectFromBucket(slice[cleanCount..], bucketStarts[b] + cleanCount, arena, rescueQuota, b, in policy,
                    isTurnBoundary, preferPotionBuckets, useRolloutScores,
                    allowDeathSaveRescue || AllowDeathSaveRescue, protectBossOffense,
                    isPreRolloutShortlist, subSlicesSorted, false, output[totalSelected..]);
        }

        // 4. Deterministic final sort so subsequent expansion wave order is invariant.
        SortByPrimaryScoreDeterministic(output[..totalSelected], arena, useRolloutScores, preserveTheft);

        // 5. Structural ExtraTurn micro-seat protection (1 replacement seat total at turn boundaries,
        //    covering both pre-rollout shortlist and final boundary without multiplying per-bucket reserves).
        if (isTurnBoundary && totalSelected >= 2 && !BaseScoreOnly)
        {
            bool hasExtraTurn = false;
            for (int i = 0; i < totalSelected; i++)
            {
                if ((arena.GetRef(output[i]).Flags & HotNodeFlags.TookExtraTurn) != 0)
                {
                    hasExtraTurn = true;
                    break;
                }
            }

            if (!hasExtraTurn)
            {
                int bestExtraId = -1;
                PrimaryScoreNodeComparer cmp = new(arena, useRolloutScores, preserveTheft);
                for (int i = 0; i < n; i++)
                {
                    int id = candidates[i];
                    if ((arena.GetRef(id).Flags & HotNodeFlags.TookExtraTurn) == 0)
                        continue;
                    if (bestExtraId < 0 || cmp.Compare(id, bestExtraId) < 0)
                        bestExtraId = id;
                }

                if (bestExtraId >= 0)
                {
                    ref readonly HotSearchNode extraNode = ref arena.GetRef(bestExtraId);
                    int extraBucket = ComputePotionBucketIndex(in extraNode);
                    bool extraHasDs = extraNode.DeathSaveUseCount != 0;
                    int replaceIdx = -1;
                    for (int i = totalSelected - 1; i >= 1; i--)
                    {
                        ref readonly HotSearchNode existing = ref arena.GetRef(output[i]);
                        if (ComputePotionBucketIndex(in existing) == extraBucket
                            && (existing.DeathSaveUseCount != 0) == extraHasDs)
                        {
                            replaceIdx = i;
                            break;
                        }
                    }

                    if (replaceIdx >= 0)
                    {
                        output[replaceIdx] = bestExtraId;
                        SortByPrimaryScoreDeterministic(output[..totalSelected], arena, useRolloutScores, preserveTheft);
                    }
                }
            }
        }

        return totalSelected;
    }

    private static int PartitionDeathSaveCandidates(Span<int> nodes, HotNodeArena arena)
    {
        int cleanCount = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (arena.GetRef(nodes[i]).DeathSaveUseCount != 0)
                continue;
            (nodes[cleanCount], nodes[i]) = (nodes[i], nodes[cleanCount]);
            cleanCount++;
        }
        return cleanCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputePotionBucketIndex(in HotSearchNode node)
        => Math.Min((int)node.ExplicitPotionCount, MaxPotionBuckets - 1);

    private static void AllocateBucketQuotas(
        ReadOnlySpan<int> counts,
        int activeBuckets,
        int totalQuota,
        bool preferPotionBuckets,
        bool relaxZeroPotionReserve,
        int minZeroPotionReservePercent,
        bool hasForcedDirectives,
        int turnLayer,
        Span<int> quotas)
    {
        quotas.Clear();
        if (activeBuckets <= 0 || totalQuota <= 0)
            return;

        if (activeBuckets == 1)
        {
            for (int b = 0; b < MaxPotionBuckets; b++)
            {
                if (counts[b] > 0)
                {
                    quotas[b] = Math.Min(counts[b], totalQuota);
                    return;
                }
            }
        }

        int remaining = totalQuota;

        // Bucket 0 reserve:
        // - When ForcedDirectiveCount > 0, shift quota out of Bucket 0 into forced-potion progress buckets (1..3+).
        // - Under Smart Phase B, protect early-turn 0-potion setup prefixes and enforce a >=25% Bucket 0 survival
        //   floor across all turns (turnLayer >= 0), honoring any higher MinZeroPotionReservePercent (up to 60%),
        //   so delayed T2-T6 potion trajectories survive even when Phase A lost.
        // - Under Phase A / single-beam without forced directives, reserve 60%.
        if (counts[0] > 0)
        {
            int zeroPct;
            bool enforceCeilFloor = false;
            if (hasForcedDirectives)
            {
                enforceCeilFloor = turnLayer < 3;
                zeroPct = enforceCeilFloor ? 35 : preferPotionBuckets ? 12 : 15;
            }
            else if (!preferPotionBuckets)
            {
                zeroPct = 60;
            }
            else
            {
                zeroPct = turnLayer <= 1
                    ? (relaxZeroPotionReserve ? 25 : 30)
                    : (relaxZeroPotionReserve ? 25 : 26);
                int floorPct = Math.Clamp(Math.Max(25, minZeroPotionReservePercent), 25, 60);
                if (zeroPct < floorPct)
                    zeroPct = floorPct;
                enforceCeilFloor = true;
            }
            int zeroTarget = enforceCeilFloor
                ? Math.Max(1, (totalQuota * zeroPct + 99) / 100)
                : Math.Max(1, (totalQuota * zeroPct) / 100);
            if (enforceCeilFloor && totalQuota > 1 && activeBuckets > 1 && zeroTarget >= totalQuota)
                zeroTarget = totalQuota - 1;
            int take = Math.Min(counts[0], zeroTarget);
            quotas[0] = take;
            remaining -= take;
        }

        int otherBuckets = 0;
        for (int b = 1; b < MaxPotionBuckets; b++)
        {
            if (counts[b] > 0)
                otherBuckets++;
        }

        if (otherBuckets > 0 && remaining > 0)
        {
            if (hasForcedDirectives)
            {
                for (int b = 1; b < MaxPotionBuckets && remaining > 0; b++)
                {
                    if (counts[b] == 0)
                        continue;
                    int share = (remaining + otherBuckets - 1) / otherBuckets;
                    int take = Math.Min(counts[b], share);
                    quotas[b] = take;
                    remaining -= take;
                    otherBuckets--;
                }
            }
            else if (!preferPotionBuckets)
            {
                // Phase A tapering across non-zero buckets: 55% / 30% / 15% for buckets 1 / 2 / 3+.
                ReadOnlySpan<int> phaseAWeights = [0, 55, 30, 15];
                int weightSum = 0;
                for (int b = 1; b < MaxPotionBuckets; b++)
                {
                    if (counts[b] > 0)
                        weightSum += phaseAWeights[b];
                }

                int budgetForOther = remaining;
                for (int b = 1; b < MaxPotionBuckets && remaining > 0; b++)
                {
                    if (counts[b] == 0)
                        continue;
                    int target = otherBuckets == 1
                        ? remaining
                        : Math.Max(1, (budgetForOther * phaseAWeights[b]) / weightSum);
                    int take = Math.Min(counts[b], Math.Min(target, remaining));
                    quotas[b] = take;
                    remaining -= take;
                }
            }
            else
            {
                if (counts[1] > 0 && otherBuckets > 1)
                {
                    int onePotPct = (turnLayer <= 1 && counts[2] > 0) ? 45 : 55;
                    int onePotTarget = Math.Max(1, (remaining * onePotPct) / 100);
                    int take1 = Math.Min(counts[1], onePotTarget);
                    quotas[1] = take1;
                    remaining -= take1;
                    otherBuckets--;
                }

                if (otherBuckets > 0 && remaining > 0)
                {
                    int share = Math.Max(1, remaining / otherBuckets);
                    for (int b = 1; b < MaxPotionBuckets && remaining > 0; b++)
                    {
                        if (counts[b] == 0 || quotas[b] > 0)
                            continue;
                        int take = Math.Min(counts[b], Math.Min(share, remaining));
                        quotas[b] = take;
                        remaining -= take;
                    }
                }
            }
        }

        int startBucket = (preferPotionBuckets || hasForcedDirectives) ? 1 : 0;
        while (remaining > 0)
        {
            bool progressed = false;
            for (int step = 0; step < MaxPotionBuckets && remaining > 0; step++)
            {
                int b = (startBucket + step) % MaxPotionBuckets;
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

    private int SelectFromBucket(
        Span<int> bucketNodes,
        int bucketOffset,
        HotNodeArena arena,
        int quota,
        int bucketIndex,
        in HotSearchPolicy policy,
        bool isTurnBoundary,
        bool preferPotionBuckets,
        bool useRolloutScores,
        bool allowDeathSaveRescue,
        bool protectBossOffense,
        bool isPreRolloutShortlist,
        bool alreadySorted,
        bool sortKeysPrebuilt,
        Span<int> dst)
    {
        int count = bucketNodes.Length;
        if (count <= quota)
        {
            bucketNodes.CopyTo(dst);
            return count;
        }

        bool hasPureGrowth = policy.HasPureGrowthTargets;
        bool hasRelic = policy.HasRelicTargets;
        bool hasAnyStrategy = policy.HasAnyStrategyTargets;
        bool preserveTheft = policy.TheftPolicy == SolverTheftPolicy.PreserveResources;
        ushort forcedPotionSlotMask = policy.ForcedPotionSlotMask;
        bool requireExplicitPotion = policy.InitialPlayerMaxHp > 0
            && policy.EffectivePotionPolicy == SolverPotionPolicy.RequireAtLeastOne;
        HpEvalContext hpCtx = new(in policy);

        // Canonical primary ranking: index 0..sortedPrefix-1 is sorted descending by PrimaryScore.
        // On large waves, use O(N) IntroSelect + O(K log K) prefix sort and lazily sort the
        // tail only if clone-capping or potion diversity ever exhausts the top `quota + 128` candidates.
        int sortedPrefix = count;
        if (!alreadySorted)
        {
            if (BaseScoreOnly)
            {
                PartialSortByPrimaryScoreDeterministic(bucketNodes, arena, useRolloutScores, preserveTheft, quota, _bucketBuffer, bucketOffset, sortKeysPrebuilt);
                bucketNodes[..quota].CopyTo(dst);
                return quota;
            }
            if (bucketIndex == 0 && count > quota + 192)
            {
                sortedPrefix = quota + 128;
                PartialSortByPrimaryScoreDeterministic(bucketNodes, arena, useRolloutScores, preserveTheft, sortedPrefix, _bucketBuffer, bucketOffset, sortKeysPrebuilt);
            }
            else
            {
                SortByPrimaryScoreDeterministic(bucketNodes, arena, useRolloutScores, preserveTheft, _bucketBuffer, bucketOffset, sortKeysPrebuilt);
            }
        }
        else if (BaseScoreOnly)
        {
            bucketNodes[..quota].CopyTo(dst);
            return quota;
        }

        // Precompute tactical signatures and compact 64-bit monotone niche fast keys in ONE pass
        // directly from HotNodeArena (parallelized across HotSearchWorkers when count >= 512).
        bool useTwoLevel = EnableEnhancedSigAndBuckets;
        Span<ulong> survKeys = _survKeys.AsSpan(0, count);
        Span<ulong> tempoKeys = _tempoKeys.AsSpan(0, count);
        Span<ulong> investKeys = _investKeys.AsSpan(0, count);
        Span<ulong> optKeys = _optKeys.AsSpan(0, count);
        Span<ulong> nodeSigs = _nodeSigs.AsSpan(0, count);
        Span<ulong> nodeFineSigs = useTwoLevel ? _nodeFineSigs.AsSpan(0, count) : Span<ulong>.Empty;
        Span<ulong> nodeStructHashes = _nodeStructHashes.AsSpan(0, count);
        bool anyStructHash = false;
        bool hasRolloutCandidates = false;
        bool hasChoiceLookaheadCandidates = false;
        if (_workers != null && _workerDop > 1 && count >= 512)
        {
            int wCount = Math.Min(_workerDop, count >> 7);
            _jobArena = arena;
            _jobSourceIds = _bucketBuffer;
            _jobSourceOffset = bucketOffset;
            _jobCount = count;
            _jobWorkers = wCount;
            _jobUseTwoLevel = useTwoLevel;
            _jobUseRolloutScores = useRolloutScores;
            _jobIsTurnBoundary = isTurnBoundary;
            _jobHasPureGrowth = hasPureGrowth;
            _jobHasRelic = hasRelic;
            _jobHasAnyStrategy = hasAnyStrategy;
            _jobPreserveTheft = preserveTheft;
            _jobHpCtx = hpCtx;
            _workers.Run(wCount, _gatherWorker);
            for (int w = 0; w < wCount; w++)
            {
                int fBase = w * 4;
                if (_workerGatherFlags[fBase] != 0) hasRolloutCandidates = true;
                if (_workerGatherFlags[fBase + 1] != 0) hasChoiceLookaheadCandidates = true;
                if (_workerGatherFlags[fBase + 2] != 0) anyStructHash = true;
            }
            if (anyStructHash)
            {
                for (int w = 0; w < wCount; w++)
                {
                    if (_workerGatherFlags[w * 4 + 2] != 0)
                        continue;
                    int start = (int)((long)w * count / wCount);
                    int end = (int)((long)(w + 1) * count / wCount);
                    nodeStructHashes.Slice(start, end - start).Clear();
                }
            }
        }
        else
        {
            GatherBucketRange(
                0, count, bucketOffset, _bucketBuffer, arena,
                useTwoLevel, useRolloutScores, isTurnBoundary, hasPureGrowth, hasRelic, hasAnyStrategy, preserveTheft, in hpCtx,
                out hasRolloutCandidates, out hasChoiceLookaheadCandidates, out anyStructHash);
        }
        if (hasRolloutCandidates)
            hasChoiceLookaheadCandidates = false;
        ReadOnlySpan<ulong> activeStructHashes = anyStructHash ? nodeStructHashes : ReadOnlySpan<ulong>.Empty;

        bool tailSorted = sortedPrefix >= count;
        Span<int> tailOrder = sortedPrefix < count ? _tailOrder.AsSpan(0, count - sortedPrefix) : Span<int>.Empty;

        int sigTableSize = ComputeSigTableSize(quota);
        int sigMask = sigTableSize - 1;
        Span<ulong> sigKeys = _sigKeys.AsSpan(0, sigTableSize);
        Span<byte> sigCounts = _sigCounts.AsSpan(0, sigTableSize);
        Span<ulong> sigFirstStruct = _sigFirstStruct.AsSpan(0, sigTableSize);
        Span<ulong> sigSecondStruct = _sigSecondStruct.AsSpan(0, sigTableSize);
        sigKeys.Clear();
        sigCounts.Clear();
        Span<ulong> fineSigKeys = Span<ulong>.Empty;
        Span<byte> fineSigCounts = Span<byte>.Empty;
        if (useTwoLevel)
        {
            fineSigKeys = _fineSigKeys.AsSpan(0, sigTableSize);
            fineSigCounts = _fineSigCounts.AsSpan(0, sigTableSize);
            fineSigKeys.Clear();
            fineSigCounts.Clear();
        }
        byte maxFineClones = useTwoLevel ? (byte)2 : (isTurnBoundary ? (byte)2 : (byte)3);
        byte maxClonesPerSig = useTwoLevel
            ? (isPreRolloutShortlist
                ? (preferPotionBuckets ? (byte)8 : (byte)6)
                : (isTurnBoundary
                    ? (byte)3
                    : (preferPotionBuckets ? (byte)6 : (byte)5)))
            : maxFineClones;

        // Mark values: 0 = unselected, 1 = selected into dst, 2 = queued in full-pool Pareto candidate set.
        Span<byte> marks = _selectedMarks.AsSpan(0, count);
        marks.Clear();
        Span<int> selectedLocalIdx = _selectedLocalIndices.AsSpan(0, quota);

        int selectedCount = 0;

        if (forcedPotionSlotMask != 0 && bucketIndex > 0 && quota >= 4)
        {
            uint progressSeen = 0;
            int progressQuota = Math.Max(1, quota / 4);
            for (int ord = 0; ord < count && selectedCount < progressQuota; ord++)
            {
                if (ord == sortedPrefix && !tailSorted)
                {
                    BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                    tailSorted = true;
                }
                int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                ref readonly HotSearchNode forcedCand = ref arena.GetRef(bucketNodes[i]);
                int completed = BitOperations.PopCount((uint)(forcedCand.PotionMask & forcedPotionSlotMask));
                uint progress = 1u << completed;
                if ((progressSeen & progress) != 0
                    || !TryConsumeTwoLevel(nodeSigs[i], useTwoLevel ? nodeFineSigs[i] : 0UL, anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                    continue;
                progressSeen |= progress;
                marks[i] = 1;
                selectedLocalIdx[selectedCount] = i;
                dst[selectedCount++] = bucketNodes[i];
            }
        }

        if (protectBossOffense && quota >= 4 && selectedCount < quota)
        {
            ReadOnlySpan<ulong> bossTempoKeys;
            if (!useRolloutScores)
            {
                bossTempoKeys = tempoKeys;
            }
            else
            {
                Span<ulong> auxKeys = _auxKeys.AsSpan(0, count);
                for (int i = 0; i < count; i++)
                {
                    ref readonly HotSearchNode n = ref arena.GetRef(bucketNodes[i]);
                    ushort r0 = n.SearchRank(false, preserveTheft);
                    ulong pfx = BuildCommonPrefix64(n.DeathSaveUseCount, r0, in n, preserveTheft, out bool stopLower);
                    auxKeys[i] = stopLower
                        ? pfx
                        : pfx | PackTempoPayload58((uint)(n.AliveEnemyCount + n.RevivingEnemyCount), n.EnemyHp, EffectiveNetHpLossCenti(in n, in hpCtx), n.Score);
                }
                bossTempoKeys = auxKeys;
            }

            selectedCount += SelectTopKUnmarked(
                bucketNodes, arena, bossTempoKeys,
                marks, nodeSigs, nodeFineSigs, activeStructHashes, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones,
                take: Math.Min(quota - selectedCount, Math.Min(4, Math.Max(1, quota / 8))), paretoExtra: 0, dst[selectedCount..], selectedLocalIdx[selectedCount..], Span<int>.Empty, out _,
                new TempoComparer(false, preserveTheft, hpCtx));
        }

        // Pass 1: Enforce two-level caps (coarseSig < maxClonesPerSig, fineSig < maxFineClones) across
        // potion-signature diversity, all MAP-Elites niches, full-pool Pareto, and capped primary spillover.

        // 0. Non-starving potion-signature diversity inside potion buckets (b >= 1):
        // Cap strictly so at least 5 slots (and >= 75% of larger buckets) ALWAYS remain for the 5 MAP-Elites niches!
        if (bucketIndex >= 1 && quota - selectedCount >= 6)
        {
            int pctCap = preferPotionBuckets ? (quota * 25) / 100 : (quota * 15) / 100;
            int potionDiversityQuota = Math.Min(
                MaxDistinctPotionSignatures,
                Math.Max(1, Math.Min(pctCap, quota - selectedCount - 5)));
            int potionDiversityLimit = selectedCount + potionDiversityQuota;

            Span<ulong> seenKeys = stackalloc ulong[MaxDistinctPotionSignatures];
            int seenCount = 0;

            // Round 1: pick best-PrimaryScore representative for each distinct (PotionMask, PotionStrategicCost).
            for (int ord = 0; ord < count && selectedCount < potionDiversityLimit && seenCount < MaxDistinctPotionSignatures; ord++)
            {
                if (ord == sortedPrefix && !tailSorted)
                {
                    BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                    tailSorted = true;
                }
                int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                if (marks[i] != 0)
                    continue;
                ref readonly HotSearchNode node = ref arena.GetRef(bucketNodes[i]);
                ulong sig = ((ulong)node.PotionMask << 32) | (uint)node.PotionStrategicCost;
                bool seen = false;
                for (int s = 0; s < seenCount; s++)
                {
                    if (seenKeys[s] == sig)
                    {
                        seen = true;
                        break;
                    }
                }
                if (seen)
                    continue;
                if (!TryConsumeTwoLevel(nodeSigs[i], useTwoLevel ? nodeFineSigs[i] : 0UL, anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                    continue;

                seenKeys[seenCount++] = sig;
                marks[i] = 1;
                selectedLocalIdx[selectedCount] = i;
                dst[selectedCount++] = bucketNodes[i];
            }

            // Round 2+ (on wide buckets with multiple potion signatures):
            // Legacy mode preserves exact Round-2 2nd rep per signature; Enhanced mode orders signatures
            // cheapest PotionStrategicCost first and round-robins up to potionDiversityLimit so cheaper
            // potions (e.g. 9-HP Common vs 18-HP Rare in Bucket 1) retain a real multi-line beachhead.
            if (quota >= 16 && seenCount > 1 && selectedCount < potionDiversityLimit)
            {
                if (useTwoLevel)
                {
                    for (int a = 1; a < seenCount; a++)
                    {
                        ulong key = seenKeys[a];
                        uint keyCost = (uint)key;
                        int j = a - 1;
                        while (j >= 0 && (uint)seenKeys[j] > keyCost)
                        {
                            seenKeys[j + 1] = seenKeys[j];
                            j--;
                        }
                        seenKeys[j + 1] = key;
                    }

                    bool anyAdded = true;
                    while (anyAdded && selectedCount < potionDiversityLimit)
                    {
                        anyAdded = false;
                        for (int s = 0; s < seenCount && selectedCount < potionDiversityLimit; s++)
                        {
                            ulong targetSig = seenKeys[s];
                            for (int ord = 0; ord < count; ord++)
                            {
                                if (ord == sortedPrefix && !tailSorted)
                                {
                                    BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                                    tailSorted = true;
                                }
                                int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                                if (marks[i] != 0)
                                    continue;
                                ref readonly HotSearchNode cand = ref arena.GetRef(bucketNodes[i]);
                                ulong sig = ((ulong)cand.PotionMask << 32) | (uint)cand.PotionStrategicCost;
                                if (sig == targetSig && TryConsumeTwoLevel(nodeSigs[i], nodeFineSigs[i], anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                                {
                                    marks[i] = 1;
                                    selectedLocalIdx[selectedCount] = i;
                                    dst[selectedCount++] = bucketNodes[i];
                                    anyAdded = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (int s = 0; s < seenCount && selectedCount < potionDiversityLimit; s++)
                    {
                        ulong targetSig = seenKeys[s];
                        for (int ord = 0; ord < count; ord++)
                        {
                            if (ord == sortedPrefix && !tailSorted)
                            {
                                BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                                tailSorted = true;
                            }
                            int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                            if (marks[i] != 0)
                                continue;
                            ref readonly HotSearchNode cand = ref arena.GetRef(bucketNodes[i]);
                            ulong sig = ((ulong)cand.PotionMask << 32) | (uint)cand.PotionStrategicCost;
                            if (sig == targetSig && TryConsumeTwoLevel(nodeSigs[i], 0UL, anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                            {
                                marks[i] = 1;
                                selectedLocalIdx[selectedCount] = i;
                                dst[selectedCount++] = bucketNodes[i];
                                break;
                            }
                        }
                    }
                }
            }
        }

        int remainingForLanes = quota - selectedCount;
        if (remainingForLanes <= 0)
            return selectedCount;

        // 5 Orthogonal MAP-Elites Niche Budgets (~35% Primary, ~18% Survival, ~15% Tempo, ~18% BoardInvestment, ~14% Optionality+Pareto).
        // Narrow buckets (R = 2..5) still guarantee Survival & BoardInvestment so scaling/survival NEVER starve!
        ComputeNicheQuotas(
            remainingForLanes,
            isTurnBoundary,
            out int primaryQuota,
            out int survivalQuota,
            out int tempoQuota,
            out int investmentQuota,
            out int optionalityQuota,
            out int paretoQuota);

        // Carved Strategy Niche (ZERO beam width increase!): ONLY when policy.HasAnyStrategyTargets,
        // carve Math.Clamp(remainingForLanes / 10, 2, 12) slots from Primary & Optionality proportionally.
        int strategyQuota = 0;
        if (hasAnyStrategy && remainingForLanes >= 3)
        {
            int desiredStrategy = remainingForLanes < 6
                ? 1
                : Math.Clamp(remainingForLanes / 10, 2, 12);
            int availPrimary = Math.Max(0, primaryQuota - 1);
            int availOpt = optionalityQuota;
            int pool = availPrimary + availOpt;
            if (desiredStrategy <= pool)
            {
                int fromOpt = pool > 0 ? Math.Min(availOpt, (desiredStrategy * availOpt + (pool >> 1)) / pool) : 0;
                int fromPrimary = desiredStrategy - fromOpt;
                if (fromPrimary > availPrimary)
                {
                    int excess = fromPrimary - availPrimary;
                    fromPrimary = availPrimary;
                    fromOpt = Math.Min(availOpt, fromOpt + excess);
                }
                primaryQuota -= fromPrimary;
                optionalityQuota -= fromOpt;
                strategyQuota = fromPrimary + fromOpt;
            }
            else
            {
                primaryQuota -= availPrimary;
                optionalityQuota -= availOpt;
                strategyQuota = availPrimary + availOpt;
                int stillNeed = desiredStrategy - strategyQuota;
                if (stillNeed > 0 && paretoQuota > 0) { int d = Math.Min(stillNeed, paretoQuota); paretoQuota -= d; strategyQuota += d; stillNeed -= d; }
                if (stillNeed > 0 && tempoQuota > 0) { int d = Math.Min(stillNeed, tempoQuota); tempoQuota -= d; strategyQuota += d; stillNeed -= d; }
                if (stillNeed > 0 && investmentQuota > 0) { int d = Math.Min(stillNeed, investmentQuota); investmentQuota -= d; strategyQuota += d; stillNeed -= d; }
                if (stillNeed > 0 && survivalQuota > 1) { int d = Math.Min(stillNeed, survivalQuota - 1); survivalQuota -= d; strategyQuota += d; }
            }
        }

        // Stack-allocated per-niche top-32 runners-up for true full-pool Pareto (7 * 32 = 224 ints = 896 B, 0 heap alloc).
        Span<int> nichePareto = stackalloc int[NicheSlotCount * PerNicheParetoTopK];
        Span<int> nicheParetoCounts = stackalloc int[NicheSlotCount];
        nicheParetoCounts.Clear();

        // Niche 1 — Primary Value (>=34% of post-carve non-strategy budget guaranteed for blended Primary,
        // while guaranteeing >=2 sidecar slots for PureRollout / ChoiceLookahead whenever eligible candidates
        // exist and primaryQuota >= 6 so strategy carve never starves choice/rollout lookahead).
        int nonStrategyBudget = Math.Max(1, remainingForLanes - strategyQuota);
        int minBlendedPrimary = Math.Min(primaryQuota, Math.Max(1, (nonStrategyBudget * 34 + 99) / 100));
        int maxPrimarySidecar = Math.Max(0, primaryQuota - minBlendedPrimary);
        int sidecarFloor = primaryQuota >= 6 ? 2 : (primaryQuota >= 3 ? 1 : 0);
        if ((hasRolloutCandidates || hasChoiceLookaheadCandidates) && primaryQuota >= 6 && maxPrimarySidecar < 2)
            maxPrimarySidecar = Math.Min(2, primaryQuota - 1);
        int rolloutPureQuota = (hasRolloutCandidates && maxPrimarySidecar > 0 && primaryQuota >= 3)
            ? Math.Min(Math.Max(sidecarFloor, (primaryQuota * 20) / 100), maxPrimarySidecar)
            : 0;
        int choiceLookaheadQuota = (hasChoiceLookaheadCandidates && maxPrimarySidecar > 0 && primaryQuota >= 3)
            ? Math.Min(Math.Max(sidecarFloor, (primaryQuota * 18) / 100), maxPrimarySidecar)
            : 0;
        int blendedPrimaryQuota = primaryQuota - rolloutPureQuota - choiceLookaheadQuota;

        int primaryAdded = 0;
        int primaryParetoCount = 0;
        for (int ord = 0; ord < count; ord++)
        {
            if (ord == sortedPrefix && !tailSorted)
            {
                BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                tailSorted = true;
            }
            int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
            if (marks[i] != 0)
                continue;
            ulong sig = nodeSigs[i];
            ulong fineSig = useTwoLevel ? nodeFineSigs[i] : 0UL;
            if (primaryAdded < blendedPrimaryQuota && selectedCount < quota)
            {
                if (!TryConsumeTwoLevel(sig, fineSig, anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                    continue;
                marks[i] = 1;
                selectedLocalIdx[selectedCount] = i;
                dst[selectedCount++] = bucketNodes[i];
                primaryAdded++;
            }
            else if (paretoQuota > 0 && selectedCount < quota && primaryParetoCount < PerNicheParetoTopK)
            {
                int existingCount = GetSigCount(sig, sigKeys, sigCounts, sigMask);
                if (existingCount >= maxClonesPerSig)
                    continue;
                int existingFine = useTwoLevel ? GetSigCount(fineSig, fineSigKeys, fineSigCounts, sigMask) : 0;
                if (useTwoLevel && existingFine >= maxFineClones)
                    continue;
                int queuedSameSig = 0;
                int queuedSameFine = 0;
                for (int q = 0; q < primaryParetoCount; q++)
                {
                    int qIdx = nichePareto[q];
                    if (nodeSigs[qIdx] == sig)
                        queuedSameSig++;
                    if (useTwoLevel && nodeFineSigs[qIdx] == fineSig)
                        queuedSameFine++;
                }
                if (existingCount + queuedSameSig >= maxClonesPerSig
                    || (useTwoLevel && existingFine + queuedSameFine >= maxFineClones))
                    continue;
                nichePareto[primaryParetoCount++] = i;
            }
            else if (primaryAdded >= blendedPrimaryQuota || selectedCount >= quota)
            {
                break;
            }
        }
        nicheParetoCounts[0] = primaryParetoCount;

        if (hasRolloutCandidates && (rolloutPureQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            Span<ulong> auxKeys = _auxKeys.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                ref readonly HotSearchNode n = ref arena.GetRef(bucketNodes[i]);
                auxKeys[i] = BuildAuxLookaheadKey64(n.SearchRank(useRolloutScores, preserveTheft), n.HasRolloutScore, n.RolloutScore);
            }
            int takeRollout = Math.Min(rolloutPureQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                auxKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                takeRollout,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(5 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[5],
                new PureRolloutComparer(useRolloutScores, preserveTheft));
        }
        else if (hasChoiceLookaheadCandidates && (choiceLookaheadQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            Span<ulong> auxKeys = _auxKeys.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                ref readonly HotSearchNode n = ref arena.GetRef(bucketNodes[i]);
                auxKeys[i] = BuildAuxLookaheadKey64(n.SearchRank(false, preserveTheft), n.HasChoiceLookahead, n.RolloutScore);
            }
            int takeLookahead = Math.Min(choiceLookaheadQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                auxKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                takeLookahead,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(5 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[5],
                new ChoiceLookaheadComparer(useRolloutScores, preserveTheft));
        }

        // Carved Strategy Niche (ONLY when policy.HasAnyStrategyTargets; zero overhead otherwise).
        if (hasAnyStrategy && (strategyQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            Span<ulong> auxKeys = _auxKeys.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                ref readonly HotSearchNode n = ref arena.GetRef(bucketNodes[i]);
                ushort rank = n.SearchRank(useRolloutScores, preserveTheft);
                ulong pfx = BuildCommonPrefix64(n.DeathSaveUseCount, rank, in n, preserveTheft, out bool stopLower);
                auxKeys[i] = stopLower
                    ? pfx
                    : pfx | PackStrategyPayload58(n.StrategyGoalHpCredit, n.StrategyGoalCount, n.RelicDistance, EffectiveNetHpLossCenti(in n, in hpCtx), PrimaryScore(in n, useRolloutScores));
            }
            int take = Math.Min(strategyQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                auxKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                take,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(6 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[6],
                new StrategyComparer(useRolloutScores, preserveTheft, hpCtx));
        }

        // Niche 2 — Survival / HP Preservation (~18%: min DeathSave [or deferred after PlayerHp when rescuing],
        // min EffectiveNetHpLossCenti, max PlayerHp + EffectiveDefense).
        if ((survivalQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            int take = Math.Min(survivalQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                survKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                take,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(1 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[1],
                new SurvivalComparer(useRolloutScores, preserveTheft, hpCtx, hasAnyStrategy));
        }

        // Niche 3 — Tempo / Kill Speed (~15%: min DeathSave, min Alive+Reviving, min EnemyHp).
        if ((tempoQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            int take = Math.Min(tempoQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                tempoKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                take,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(2 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[2],
                new TempoComparer(useRolloutScores, preserveTheft, hpCtx));
        }

        // Niche 4 — Generic Persistent Board Investment (~18%: unclamped domain-agnostic state delta, ZERO card IDs).
        if ((investmentQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            int take = Math.Min(investmentQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                investKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                take,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(3 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[3],
                new BoardInvestmentComparer(useRolloutScores, preserveTheft, hpCtx));
        }

        // Niche 5a — Optionality / Mid-Turn Combo (max PlayableHandCount + Energy/Stars + DrawNextTurn).
        if ((optionalityQuota > 0 || paretoQuota > 0) && selectedCount < quota)
        {
            int take = Math.Min(optionalityQuota, quota - selectedCount);
            selectedCount += SelectTopKUnmarked(
                bucketNodes,
                arena,
                optKeys,
                marks,
                nodeSigs,
                nodeFineSigs,
                activeStructHashes,
                sigKeys,
                sigCounts,
                sigFirstStruct,
                sigSecondStruct,
                fineSigKeys,
                fineSigCounts,
                sigMask,
                maxClonesPerSig,
                maxFineClones,
                take,
                paretoQuota > 0 ? PerNicheParetoTopK : 0,
                dst[selectedCount..],
                selectedLocalIdx[selectedCount..],
                nichePareto.Slice(4 * PerNicheParetoTopK, PerNicheParetoTopK),
                out nicheParetoCounts[4],
                new OptionalityComparer(useRolloutScores, isTurnBoundary, preserveTheft, hpCtx));
        }

        // Niche 5b — True Full-Pool Pareto scanning top-32 from EACH niche (round-robin interleaved so
        // deferred BoardInvestment / Survival / Tempo / Optionality lines ranked #150..#1000 by raw Score are visible!).
        if (paretoQuota > 0 && selectedCount < quota)
        {
            Span<int> paretoPool = stackalloc int[NicheSlotCount * PerNicheParetoTopK];
            int paretoPoolCount = 0;

            // Round-robin interleave order: Strategy(6, if active), BoardInvestment(3), Survival(1), Tempo(2), Optionality(4), PureRollout(5), Primary(0).
            ReadOnlySpan<int> nicheOrderWithStrategy = [6, 3, 1, 2, 4, 5, 0];
            ReadOnlySpan<int> nicheOrderDefault = [3, 1, 2, 4, 5, 0];
            ReadOnlySpan<int> nicheOrder = hasAnyStrategy ? nicheOrderWithStrategy : nicheOrderDefault;
            for (int rank = 0; rank < PerNicheParetoTopK; rank++)
            {
                for (int k = 0; k < nicheOrder.Length; k++)
                {
                    int slot = nicheOrder[k];
                    if (rank >= nicheParetoCounts[slot])
                        continue;
                    int idx = nichePareto[slot * PerNicheParetoTopK + rank];
                    if (marks[idx] != 0)
                        continue;
                    if (GetSigCount(nodeSigs[idx], sigKeys, sigCounts, sigMask) >= maxClonesPerSig
                        || (useTwoLevel && GetSigCount(nodeFineSigs[idx], fineSigKeys, fineSigCounts, sigMask) >= maxFineClones))
                        continue;
                    marks[idx] = 2;
                    paretoPool[paretoPoolCount++] = idx;
                }
            }

            if (paretoPoolCount > 0)
            {
                int paretoBudget = Math.Min(paretoQuota, quota - selectedCount);
                int paretoAdded = 0;

                Span<byte> paretoAlive = stackalloc byte[paretoPoolCount];
                Span<ulong> paretoSigs = stackalloc ulong[paretoPoolCount];
                Span<ulong> paretoFineSigs = useTwoLevel ? stackalloc ulong[paretoPoolCount] : Span<ulong>.Empty;
                for (int j = 0; j < paretoPoolCount; j++)
                {
                    int pIdx = paretoPool[j];
                    paretoAlive[j] = 1;
                    paretoSigs[j] = nodeSigs[pIdx];
                    if (useTwoLevel)
                        paretoFineSigs[j] = nodeFineSigs[pIdx];
                }

                bool simplePareto = !allowDeathSaveRescue
                    && !preserveTheft
                    && forcedPotionSlotMask == 0
                    && !requireExplicitPotion
                    && !hasPureGrowth
                    && !hasRelic;

                if (simplePareto)
                {
                    Span<ParetoDomKey> selDom = _selDom.AsSpan(0, quota);
                    int selDomCount = selectedCount;
                    for (int s = 0; s < selDomCount; s++)
                    {
                        ref readonly HotSearchNode sn = ref arena.GetRef(bucketNodes[selectedLocalIdx[s]]);
                        selDom[s] = ParetoDomKey.Create(in sn, sn.SearchRank(useRolloutScores, false), EffectiveNetHpLossCenti(in sn, in hpCtx), PrimaryScore(in sn, useRolloutScores));
                    }
                    Span<ParetoDomKey> poolDom = _poolDom.AsSpan(0, paretoPoolCount);
                    for (int j = 0; j < paretoPoolCount; j++)
                    {
                        ref readonly HotSearchNode pn = ref arena.GetRef(bucketNodes[paretoPool[j]]);
                        poolDom[j] = ParetoDomKey.Create(in pn, pn.SearchRank(useRolloutScores, false), EffectiveNetHpLossCenti(in pn, in hpCtx), PrimaryScore(in pn, useRolloutScores));
                    }

                    for (int p = 0; p < paretoPoolCount && paretoAdded < paretoBudget; p++)
                    {
                        if (paretoAlive[p] == 0)
                            continue;

                        ref readonly ParetoDomKey candDom = ref poolDom[p];
                        bool dominated = false;
                        for (int s = 0; s < selDomCount; s++)
                        {
                            if (selDom[s].DominatesSimple(in candDom))
                            {
                                dominated = true;
                                break;
                            }
                        }
                        if (!dominated)
                        {
                            for (int j = 0; j < paretoPoolCount; j++)
                            {
                                if (j == p || paretoAlive[j] == 0)
                                    continue;
                                if (poolDom[j].DominatesSimple(in candDom))
                                {
                                    dominated = true;
                                    break;
                                }
                            }
                        }
                        if (dominated)
                            continue;

                        int candIdx = paretoPool[p];
                        ulong candSig = paretoSigs[p];
                        ulong candFineSig = useTwoLevel ? paretoFineSigs[p] : 0UL;
                        if (!TryConsumeTwoLevel(candSig, candFineSig, anyStructHash ? nodeStructHashes[candIdx] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                            continue;

                        marks[candIdx] = 1;
                        paretoAlive[p] = 0;
                        selDom[selDomCount++] = candDom;
                        selectedLocalIdx[selectedCount] = candIdx;
                        dst[selectedCount++] = bucketNodes[candIdx];
                        paretoAdded++;

                        bool coarseSat = GetSigCount(candSig, sigKeys, sigCounts, sigMask) >= maxClonesPerSig;
                        bool fineSat = useTwoLevel && GetSigCount(candFineSig, fineSigKeys, fineSigCounts, sigMask) >= maxFineClones;
                        if (coarseSat || fineSat)
                        {
                            for (int j = 0; j < paretoPoolCount; j++)
                            {
                                if (paretoAlive[j] == 0)
                                    continue;
                                if ((coarseSat && paretoSigs[j] == candSig)
                                    || (fineSat && paretoFineSigs[j] == candFineSig))
                                {
                                    paretoAlive[j] = 0;
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (int p = 0; p < paretoPoolCount && paretoAdded < paretoBudget; p++)
                    {
                        if (paretoAlive[p] == 0)
                            continue;

                        int candIdx = paretoPool[p];
                        ulong candSig = paretoSigs[p];
                        ulong candFineSig = useTwoLevel ? paretoFineSigs[p] : 0UL;
                        ref readonly HotSearchNode cand = ref arena.GetRef(bucketNodes[candIdx]);

                        if (IsDominatedInFullPoolPareto(
                                in cand,
                                bucketNodes,
                                arena,
                                paretoAlive,
                                selectedLocalIdx[..selectedCount],
                                paretoPool[..paretoPoolCount],
                                p,
                                useRolloutScores,
                                allowDeathSaveRescue,
                                preserveTheft,
                                forcedPotionSlotMask,
                                requireExplicitPotion,
                                hasPureGrowth,
                                hasRelic,
                                in hpCtx))
                        {
                            continue;
                        }

                        if (!TryConsumeTwoLevel(candSig, candFineSig, anyStructHash ? nodeStructHashes[candIdx] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                            continue;

                        marks[candIdx] = 1;
                        paretoAlive[p] = 0;
                        selectedLocalIdx[selectedCount] = candIdx;
                        dst[selectedCount++] = bucketNodes[candIdx];
                        paretoAdded++;

                        bool coarseSat = GetSigCount(candSig, sigKeys, sigCounts, sigMask) >= maxClonesPerSig;
                        bool fineSat = useTwoLevel && GetSigCount(candFineSig, fineSigKeys, fineSigCounts, sigMask) >= maxFineClones;
                        if (coarseSat || fineSat)
                        {
                            for (int j = 0; j < paretoPoolCount; j++)
                            {
                                if (paretoAlive[j] == 0)
                                    continue;
                                if ((coarseSat && paretoSigs[j] == candSig)
                                    || (fineSat && paretoFineSigs[j] == candFineSig))
                                {
                                    paretoAlive[j] = 0;
                                }
                            }
                        }
                    }
                }
            }
        }

        // Pass 1 spillover: fill any unused niche/Pareto quota in PrimaryScore order while respecting both caps.
        for (int ord = 0; ord < count && selectedCount < quota; ord++)
        {
            if (ord == sortedPrefix && !tailSorted)
            {
                BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                tailSorted = true;
            }
            int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
            if (marks[i] == 1)
                continue;
            if (!TryConsumeTwoLevel(nodeSigs[i], useTwoLevel ? nodeFineSigs[i] : 0UL, anyStructHash ? nodeStructHashes[i] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                continue;
            marks[i] = 1;
            selectedLocalIdx[selectedCount] = i;
            dst[selectedCount++] = bucketNodes[i];
        }

        if (selectedCount < quota)
        {
            // Pass 2a-fine spillover (two-level structural priority fallback): when two-level capping is active,
            // relax coarse cap first while still capping identical fine structures so distinct enemy/deck states
            // precede 3rd+ clones.
            if (useTwoLevel)
            {
                for (int ord = 0; ord < count && selectedCount < quota; ord++)
                {
                    if (ord == sortedPrefix && !tailSorted)
                    {
                        BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                        tailSorted = true;
                    }
                    int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                    if (marks[i] == 1)
                        continue;
                    if (!TryConsumeSimpleSig(nodeFineSigs[i], fineSigKeys, fineSigCounts, sigMask, maxFineClones))
                        continue;
                    marks[i] = 1;
                    selectedLocalIdx[selectedCount] = i;
                    dst[selectedCount++] = bucketNodes[i];
                }
            }

            // Pass 2a-struct spillover (structural diversity before duplicates): when StructuralHash is populated,
            // relax the coarse tactical signature cap while still preferring unseen StructuralHash values
            // (0 heap allocations by reusing the idle _heapSigKeys buffer; load factor <= 0.25).
            if (selectedCount < quota && anyStructHash)
            {
                Span<ulong> seenStructs = _heapSigKeys.AsSpan(0, sigTableSize);
                seenStructs.Clear();
                for (int s = 0; s < selectedCount; s++)
                {
                    ulong h = nodeStructHashes[selectedLocalIdx[s]];
                    if (h != 0UL)
                        TryInsertUniqueHash(h, seenStructs, sigMask);
                }

                for (int ord = 0; ord < count && selectedCount < quota; ord++)
                {
                    if (ord == sortedPrefix && !tailSorted)
                    {
                        BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                        tailSorted = true;
                    }
                    int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                    if (marks[i] == 1)
                        continue;
                    ulong h = nodeStructHashes[i];
                    if (h == 0UL || !TryInsertUniqueHash(h, seenStructs, sigMask))
                        continue;
                    marks[i] = 1;
                    selectedLocalIdx[selectedCount] = i;
                    dst[selectedCount++] = bucketNodes[i];
                }
            }

            // Pass 2b spillover (narrow-tree fallback): if distinct tactical signatures and structures are
            // exhausted before reaching quota, fill remaining slots in deterministic PrimaryScore order
            // so zero beam slots are wasted.
            for (int ord = 0; ord < count && selectedCount < quota; ord++)
            {
                if (ord == sortedPrefix && !tailSorted)
                {
                    BuildSortedTailOrder(sortedPrefix, count, bucketNodes, arena, useRolloutScores, preserveTheft, tailOrder);
                    tailSorted = true;
                }
                int i = ord < sortedPrefix ? ord : tailOrder[ord - sortedPrefix];
                if (marks[i] == 1)
                    continue;
                marks[i] = 1;
                selectedLocalIdx[selectedCount] = i;
                dst[selectedCount++] = bucketNodes[i];
            }
        }

        return selectedCount;
    }

    private static void ComputeNicheQuotas(
        int remaining,
        bool isTurnBoundary,
        out int primaryQuota,
        out int survivalQuota,
        out int tempoQuota,
        out int investmentQuota,
        out int optionalityQuota,
        out int paretoQuota)
    {
        primaryQuota = 0;
        survivalQuota = 0;
        tempoQuota = 0;
        investmentQuota = 0;
        optionalityQuota = 0;
        paretoQuota = 0;

        switch (remaining)
        {
            case <= 0:
                return;
            case 1:
                primaryQuota = 1;
                return;
            case 2:
                primaryQuota = 1;
                survivalQuota = 1;
                return;
            case 3:
                primaryQuota = 1;
                survivalQuota = 1;
                investmentQuota = 1;
                return;
            case 4:
                primaryQuota = 1;
                survivalQuota = 1;
                tempoQuota = 1;
                investmentQuota = 1;
                return;
            case 5:
                primaryQuota = 1;
                survivalQuota = 1;
                tempoQuota = 1;
                investmentQuota = 1;
                paretoQuota = 1;
                return;
            default:
                if (isTurnBoundary)
                {
                    survivalQuota = Math.Max(1, (remaining * 16) / 100);
                    tempoQuota = Math.Max(1, (remaining * 13) / 100);
                    investmentQuota = Math.Max(1, (remaining * 16) / 100);
                    int niche5Total = Math.Max(1, (remaining * 12) / 100);
                    optionalityQuota = niche5Total >= 2
                        ? Math.Max(1, (niche5Total * 35 + 50) / 100)
                        : 0;
                    paretoQuota = niche5Total - optionalityQuota;
                    primaryQuota = Math.Max(1, remaining - survivalQuota - tempoQuota - investmentQuota - niche5Total);
                }
                else
                {
                    // Mid-turn protects Combo (PlayableHandCount + Energy readiness) >= 10% and Primary >= 34%.
                    survivalQuota = Math.Max(1, (remaining * 14) / 100);
                    tempoQuota = Math.Max(1, (remaining * 11) / 100);
                    investmentQuota = Math.Max(1, (remaining * 14) / 100);
                    optionalityQuota = Math.Max((remaining * 10 + 99) / 100, (remaining * 12) / 100);
                    paretoQuota = remaining >= 10 ? Math.Max(1, (remaining * 7) / 100) : 0;
                    primaryQuota = Math.Max(1, remaining - survivalQuota - tempoQuota - investmentQuota - optionalityQuota - paretoQuota);
                }
                return;
        }
    }

    private readonly struct HpEvalContext
    {
        public readonly PostCombatRelicHealProfile PostCombatRelicHeal;
        public readonly BossHpRelief BossHpRelief;
        public readonly int InitialPlayerHp;
        public readonly int InitialPlayerMaxHp;
        public readonly byte FeedMaxHpPerKill;
        public readonly int AlchemizeGrowthBudget;
        public readonly bool IgnoreLongTermRewards;
        public readonly bool HasMeatOnTheBoneTarget;

        public HpEvalContext(in HotSearchPolicy policy)
        {
            PostCombatRelicHeal = policy.PostCombatRelicHeal;
            BossHpRelief = policy.StrategicBossHpRelief;
            InitialPlayerHp = policy.InitialPlayerHp;
            InitialPlayerMaxHp = policy.InitialPlayerMaxHp;
            FeedMaxHpPerKill = policy.FeedMaxHpPerKill;
            AlchemizeGrowthBudget = policy.EffectiveGrowthBudgets.Alchemize;
            IgnoreLongTermRewards = policy.IgnoreLongTermRewards;
            HasMeatOnTheBoneTarget = policy.HasMeatOnTheBoneTarget;
        }
    }

    private interface INodeRankComparer
    {
        int Compare(in HotSearchNode a, in HotSearchNode b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BiasU64(long v) => unchecked((ulong)v ^ (1UL << 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong DescU64(long v) => ~BiasU64(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort BiasI16(short v) => (ushort)((uint)(ushort)v ^ 0x8000u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort DescI16(short v) => (ushort)~BiasI16(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackDescPrimary16(long primary)
    {
        if (primary >= 16_776_704L)
            return 0u;
        if (primary < -16_777_216L)
            return 65535u;
        return 65534u - (uint)((primary + 16_777_216L) >> 9);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BuildCommonPrefix64(byte ds, ushort rank, in HotSearchNode n, bool preserveTheft, out bool stopLower)
    {
        if (ds != 0)
        {
            stopLower = true;
            ulong descRank11 = 2047UL - Math.Min((ulong)rank, 2047UL);
            return (1UL << 63) | ((ulong)ds << 55) | (descRank11 << 44);
        }

        ulong r3;
        if (rank >= 1030)
        {
            if (rank <= 1033)
            {
                r3 = (ulong)(1033 - rank); // 1033->0, 1032->1, 1031->2, 1030->3
            }
            else
            {
                stopLower = true;
                return 0UL;
            }
        }
        else if (rank >= 2)
        {
            stopLower = true;
            return (4UL << 60) | ((ulong)(1029 - rank) << 49);
        }
        else
        {
            r3 = (ulong)(6 - rank); // 1->5, 0->6
        }

        ulong top4 = r3 << 60;
        if (!preserveTheft)
        {
            stopLower = false;
            return top4;
        }
        bool escaped = IsIrrecoverableTheftNode(in n);
        bool forfeit = (n.Flags & HotNodeFlags.ForfeitsGold) != 0;
        if (escaped)
        {
            stopLower = true;
            return top4 | (1UL << 59) | (forfeit ? (1UL << 58) : 0UL) | ((ulong)BiasI16(n.OutstandingStolen) << 42);
        }
        stopLower = false;
        return top4 | (forfeit ? (1UL << 58) : 0UL);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackSurvivalPayload58(int survNetLoss, int buf, int playerHp, int enemyHp, long primary)
    {
        if (survNetLoss < -32767)
            return 0UL;
        if (survNetLoss > 32766)
            return 0x03FF_FFFF_FFFF_FFFFUL;
        ulong u1 = (ulong)(uint)(survNetLoss + 32768) << 42;

        if (buf > 2045)
            return u1;
        if (buf < 0)
            return u1 | 0x0000_03FF_FFFF_FFFFUL;
        ulong u2 = u1 | ((ulong)(uint)(2046 - buf) << 31);

        if (playerHp > 1021)
            return u2;
        if (playerHp < 0)
            return u2 | 0x0000_0000_7FFF_FFFFUL;
        ulong u3 = u2 | ((ulong)(uint)(1022 - playerHp) << 21);

        if (enemyHp < 0)
            return u3;
        if (enemyHp > 2045)
            return u3 | 0x0000_0000_001F_FFFFUL;
        ulong u4 = u3 | ((ulong)(uint)(enemyHp + 1) << 10);

        return u4 | (PackDescPrimary16(primary) >> 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackTempoPayload58(uint remEnemies, int enemyHp, int netLoss, long primary)
    {
        if (remEnemies > 29u)
            return 0x03FF_FFFF_FFFF_FFFFUL;
        ulong u1 = (ulong)(remEnemies + 1u) << 53;

        if (enemyHp < 0)
            return u1;
        if (enemyHp > 1_048_573)
            return u1 | 0x001F_FFFF_FFFF_FFFFUL;
        ulong u2 = u1 | ((ulong)(uint)(enemyHp + 1) << 33);

        if (netLoss < -65535)
            return u2;
        if (netLoss > 65534)
            return u2 | 0x0000_0001_FFFF_FFFFUL;
        ulong u3 = u2 | ((ulong)(uint)(netLoss + 65536) << 16);

        return u3 | PackDescPrimary16(primary);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackBoardInvestmentPayload58(long scaledInvest, int netLoss, int setupScore, long primary)
    {
        if (scaledInvest > 131_070L)
            return 0UL;
        if (scaledInvest < -131_071L)
            return 0x03FF_FFFF_FFFF_FFFFUL;
        ulong u1 = (ulong)(uint)(131_071L - scaledInvest) << 40;

        if (netLoss < -32767)
            return u1;
        if (netLoss > 32766)
            return u1 | 0x0000_00FF_FFFF_FFFFUL;
        ulong u2 = u1 | ((ulong)(uint)(netLoss + 32768) << 24);

        if (setupScore > 1022)
            return u2;
        if (setupScore < -1023)
            return u2 | 0x0000_0000_00FF_FFFFUL;
        ulong u3 = u2 | ((ulong)(uint)(1023 - setupScore) << 13);

        return u3 | (PackDescPrimary16(primary) >> 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackOptionalityPayload58(
        bool isTurnBoundary,
        short optScore,
        byte playableHand,
        byte energy,
        long scaledInvest,
        int netLoss,
        long primary)
    {
        ulong u1;
        if (isTurnBoundary)
        {
            u1 = 0UL;
        }
        else
        {
            int combo = optScore + playableHand + Math.Min((int)energy, 6);
            if (combo > 510)
                return 0UL;
            if (combo < -511)
                return 0x03FF_FFFF_FFFF_FFFFUL;
            u1 = (ulong)(uint)(511 - combo) << 48;
        }

        if (optScore > 510)
            return u1;
        if (optScore < -511)
            return u1 | 0x0000_FFFF_FFFF_FFFFUL;
        ulong u2 = u1 | ((ulong)(uint)(511 - optScore) << 38);

        if (scaledInvest > 8190L)
            return u2;
        if (scaledInvest < -8191L)
            return u2 | 0x0000_003F_FFFF_FFFFUL;
        ulong u3 = u2 | ((ulong)(uint)(8191L - scaledInvest) << 24);

        if (netLoss < -8191)
            return u3;
        if (netLoss > 8190)
            return u3 | 0x0000_0000_00FF_FFFFUL;
        ulong u4 = u3 | ((ulong)(uint)(netLoss + 8192) << 10);

        return u4 | (PackDescPrimary16(primary) >> 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackStrategyPayload58(int goalHp, int goalCount, ushort relicDist, int netLoss, long primary)
    {
        if (goalHp > 8190)
            return 0UL;
        if (goalHp < -8191)
            return 0x03FF_FFFF_FFFF_FFFFUL;
        ulong u1 = (ulong)(uint)(8191 - goalHp) << 44;

        if (goalCount > 2046)
            return u1;
        if (goalCount < -2047)
            return u1 | 0x0000_0FFF_FFFF_FFFFUL;
        ulong u2 = u1 | ((ulong)(uint)(2047 - goalCount) << 32);

        if (relicDist > 1021)
            return u2 | 0x0000_0000_FFFF_FFFFUL;
        ulong u3 = u2 | ((ulong)(uint)(relicDist + 1) << 22);

        if (netLoss < -2047)
            return u3;
        if (netLoss > 2046)
            return u3 | 0x0000_0000_003F_FFFFUL;
        ulong u4 = u3 | ((ulong)(uint)(netLoss + 2048) << 10);

        return u4 | (PackDescPrimary16(primary) >> 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BuildAuxLookaheadKey64(ushort rank, bool hasFlag, long rolloutScore)
    {
        ulong descRank11 = 2047UL - Math.Min((ulong)rank, 2047UL);
        ulong notHas1 = hasFlag ? 0UL : 1UL;
        ulong descRoll52 = hasFlag ? (DescU64(rolloutScore) >> 12) : 0UL;
        return (descRank11 << 53) | (notHas1 << 52) | descRoll52;
    }

    private readonly struct StrategyComparer(
        bool useRolloutScores,
        bool preserveTheft,
        HpEvalContext hpCtx) : INodeRankComparer
    {
        private readonly HpEvalContext _hpCtx = hpCtx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareStrategy(in a, in b, useRolloutScores, preserveTheft, in _hpCtx);
    }

    private readonly struct SurvivalComparer(
        bool useRolloutScores,
        bool preserveTheft,
        HpEvalContext hpCtx,
        bool hasAnyStrategyTargets) : INodeRankComparer
    {
        private readonly HpEvalContext _hpCtx = hpCtx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareSurvival(in a, in b, useRolloutScores, preserveTheft, in _hpCtx, hasAnyStrategyTargets);
    }

    private readonly struct TempoComparer(
        bool useRolloutScores,
        bool preserveTheft,
        HpEvalContext hpCtx) : INodeRankComparer
    {
        private readonly HpEvalContext _hpCtx = hpCtx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareTempo(in a, in b, useRolloutScores, preserveTheft, in _hpCtx);
    }

    private readonly struct BoardInvestmentComparer(
        bool useRolloutScores,
        bool preserveTheft,
        HpEvalContext hpCtx) : INodeRankComparer
    {
        private readonly HpEvalContext _hpCtx = hpCtx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareBoardInvestment(in a, in b, useRolloutScores, preserveTheft, in _hpCtx);
    }

    private readonly struct OptionalityComparer(
        bool useRolloutScores,
        bool isTurnBoundary,
        bool preserveTheft,
        HpEvalContext hpCtx) : INodeRankComparer
    {
        private readonly HpEvalContext _hpCtx = hpCtx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareOptionality(in a, in b, useRolloutScores, isTurnBoundary, preserveTheft, in _hpCtx);
    }

    private readonly struct PureRolloutComparer(bool useRolloutScores, bool preserveTheft) : INodeRankComparer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => ComparePureRollout(in a, in b, useRolloutScores, preserveTheft);
    }

    private readonly struct ChoiceLookaheadComparer(bool useRolloutScores, bool preserveTheft) : INodeRankComparer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(in HotSearchNode a, in HotSearchNode b)
            => CompareChoiceLookahead(in a, in b, useRolloutScores, preserveTheft);
    }

    /// <summary>
    /// Single-pass O(N) per-signature-capped bounded max-heap top-K selection over unmarked candidates
    /// using precomputed 64-bit monotone keys with 4-way fast-reject scanning and exact fallback on key ties.
    /// Zero heap allocations, zero delegate indirection, 100% bit-exact deterministic.
    /// </summary>
    private int SelectTopKUnmarked<TComparer>(
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        ReadOnlySpan<ulong> fastKeys,
        Span<byte> marks,
        ReadOnlySpan<ulong> nodeSigs,
        ReadOnlySpan<ulong> nodeFineSigs,
        ReadOnlySpan<ulong> nodeStructHashes,
        Span<ulong> sigKeys,
        Span<byte> sigCounts,
        Span<ulong> sigFirstStruct,
        Span<ulong> sigSecondStruct,
        Span<ulong> fineSigKeys,
        Span<byte> fineSigCounts,
        int sigMask,
        byte maxClonesPerSig,
        byte maxFineClones,
        int take,
        int paretoExtra,
        Span<int> dst,
        Span<int> selectedLocalIdxDst,
        Span<int> paretoOut,
        out int paretoCount,
        TComparer comparer)
        where TComparer : struct, INodeRankComparer
    {
        paretoCount = 0;
        int totalK = take + paretoExtra;
        if (totalK <= 0)
            return 0;

        int count = bucketNodes.Length;
        Span<TopKHeapEntry> heap = _heapEntries.AsSpan(0, totalK);
        int heapSize = 0;
        ulong worstKey = ulong.MaxValue;
        bool hasStructHashes = !nodeStructHashes.IsEmpty;

        int heapSigTableSize = ComputeSigTableSize(totalK);
        int heapSigMask = heapSigTableSize - 1;
        Span<ulong> heapSigKeys = _heapSigKeys.AsSpan(0, heapSigTableSize);
        Span<byte> heapSigCounts = _heapSigCounts.AsSpan(0, heapSigTableSize);
        Span<int> heapSigWorstIdx = _heapSigWorstIdx.AsSpan(0, heapSigTableSize);
        heapSigKeys.Clear();

        int i = 0;
        while (i < count)
        {
            ulong fk;
            if (heapSize == totalK)
            {
                ulong wk = worstKey;
                while (i + 4 <= count)
                {
                    ulong k0 = fastKeys[i];
                    ulong k1 = fastKeys[i + 1];
                    ulong k2 = fastKeys[i + 2];
                    ulong k3 = fastKeys[i + 3];
                    if ((k0 > wk) & (k1 > wk) & (k2 > wk) & (k3 > wk))
                    {
                        i += 4;
                        continue;
                    }
                    if (k0 > wk)
                    {
                        i++;
                        if (k1 > wk)
                        {
                            i++;
                            if (k2 > wk)
                                i++;
                        }
                    }
                    break;
                }
                if (i >= count)
                    break;
                fk = fastKeys[i];
                if (fk > wk)
                {
                    i++;
                    continue;
                }
                if (marks[i] != 0)
                {
                    i++;
                    continue;
                }
                if (fk == wk && !IsBetterExact(i, heap[0].Idx, bucketNodes, arena, comparer))
                {
                    i++;
                    continue;
                }
            }
            else
            {
                if (marks[i] != 0)
                {
                    i++;
                    continue;
                }
                fk = fastKeys[i];
            }

            int curIdx = i++;
            ulong sig = nodeSigs[curIdx];
            int rem = maxClonesPerSig - GetSigCount(sig, sigKeys, sigCounts, sigMask);
            if (rem <= 0)
                continue;
            if (!fineSigKeys.IsEmpty && GetSigCount(nodeFineSigs[curIdx], fineSigKeys, fineSigCounts, sigMask) >= maxFineClones)
                continue;

            ulong candStruct = hasStructHashes ? nodeStructHashes[curIdx] : 0UL;
            if (candStruct != 0UL && IsStructuralDuplicateInSelected(sig, candStruct, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, sigMask))
                continue;

            int slot = (int)sig & heapSigMask;
            int inHeap = 0;
            while (true)
            {
                ulong k = heapSigKeys[slot];
                if (k == 0UL)
                    break;
                if (k == sig)
                {
                    inHeap = heapSigCounts[slot];
                    break;
                }
                slot = (slot + 1) & heapSigMask;
            }

            // Dedup identical StructuralHash within heap when structural dedup is enabled (8-byte compare, zero arena reads).
            if (inHeap > 0 && candStruct != 0UL)
            {
                int dupPos = -1;
                for (int h = 0; h < heapSize; h++)
                {
                    int hIdx = heap[h].Idx;
                    if (nodeSigs[hIdx] == sig && nodeStructHashes[hIdx] == candStruct)
                    {
                        dupPos = h;
                        break;
                    }
                }

                if (dupPos >= 0)
                {
                    if (IsBetterFast(fk, curIdx, heap[dupPos].Key, heap[dupPos].Idx, bucketNodes, arena, comparer))
                    {
                        heap[dupPos] = new TopKHeapEntry { Key = fk, Idx = curIdx };
                        SiftDownHeap(heap, heapSize, dupPos, bucketNodes, arena, comparer);
                        if (heapSize == totalK)
                            worstKey = heap[0].Key;
                        heapSigWorstIdx[slot] = -1;
                    }
                    continue;
                }
            }

            if (inHeap < rem)
            {
                if (heapSize < totalK)
                {
                    int pos = heapSize++;
                    heap[pos] = new TopKHeapEntry { Key = fk, Idx = curIdx };
                    while (pos > 0)
                    {
                        int parent = (pos - 1) >> 1;
                        // Max-heap by "worse": keep WORST of top-K at heap[0].
                        if (IsBetterFast(heap[parent].Key, heap[parent].Idx, heap[pos].Key, heap[pos].Idx, bucketNodes, arena, comparer))
                        {
                            (heap[parent], heap[pos]) = (heap[pos], heap[parent]);
                            pos = parent;
                        }
                        else
                        {
                            break;
                        }
                    }

                    if (heapSize == totalK)
                        worstKey = heap[0].Key;

                    if (inHeap == 0)
                    {
                        heapSigKeys[slot] = sig;
                        heapSigCounts[slot] = 1;
                        heapSigWorstIdx[slot] = curIdx;
                    }
                    else
                    {
                        heapSigCounts[slot] = (byte)(inHeap + 1);
                        int prevWorst = heapSigWorstIdx[slot];
                        if (prevWorst >= 0 && IsBetterFast(fastKeys[prevWorst], prevWorst, fk, curIdx, bucketNodes, arena, comparer))
                            heapSigWorstIdx[slot] = curIdx;
                    }
                }
                else
                {
                    int evicted = heap[0].Idx;
                    ulong evictedSig = nodeSigs[evicted];
                    heap[0] = new TopKHeapEntry { Key = fk, Idx = curIdx };
                    SiftDownHeap(heap, heapSize, 0, bucketNodes, arena, comparer);
                    worstKey = heap[0].Key;

                    if (evictedSig == sig)
                    {
                        heapSigWorstIdx[slot] = inHeap == 1 ? curIdx : -1;
                    }
                    else
                    {
                        HeapSigDecrement(evictedSig, heapSigKeys, heapSigCounts, heapSigWorstIdx, heapSigMask);
                        HeapSigIncrement(
                            sig,
                            fk,
                            curIdx,
                            fastKeys,
                            heapSigKeys,
                            heapSigCounts,
                            heapSigWorstIdx,
                            heapSigMask,
                            bucketNodes,
                            arena,
                            comparer);
                    }
                }
            }
            else
            {
                // Heap already holds `rem` candidates for `sig`: only upgrade if `curIdx` strictly beats the worst of `sig`.
                int cachedWorst = heapSigWorstIdx[slot];
                if (cachedWorst >= 0 && !IsBetterFast(fk, curIdx, fastKeys[cachedWorst], cachedWorst, bucketNodes, arena, comparer))
                    continue;

                int worstPos = -1;
                for (int h = 0; h < heapSize; h++)
                {
                    if (nodeSigs[heap[h].Idx] != sig)
                        continue;
                    if (worstPos < 0 || IsBetterFast(heap[worstPos].Key, heap[worstPos].Idx, heap[h].Key, heap[h].Idx, bucketNodes, arena, comparer))
                        worstPos = h;
                }

                if (worstPos < 0 || !IsBetterFast(fk, curIdx, heap[worstPos].Key, heap[worstPos].Idx, bucketNodes, arena, comparer))
                {
                    if (worstPos >= 0)
                        heapSigWorstIdx[slot] = heap[worstPos].Idx;
                    continue;
                }

                heap[worstPos] = new TopKHeapEntry { Key = fk, Idx = curIdx };
                SiftDownHeap(heap, heapSize, worstPos, bucketNodes, arena, comparer);
                if (heapSize == totalK)
                    worstKey = heap[0].Key;
                heapSigWorstIdx[slot] = rem == 1 ? curIdx : -1;
            }
        }

        if (heapSize == 0)
            return 0;

        // Insertion-sort the <= totalK winners best-first (canonical deterministic order).
        for (int s = 1; s < heapSize; s++)
        {
            TopKHeapEntry key = heap[s];
            int j = s - 1;
            while (j >= 0 && IsBetterFast(key.Key, key.Idx, heap[j].Key, heap[j].Idx, bucketNodes, arena, comparer))
            {
                heap[j + 1] = heap[j];
                j--;
            }
            heap[j + 1] = key;
        }

        int added = 0;
        int extraCount = 0;
        int maxAdd = Math.Min(take, dst.Length);
        int maxExtra = Math.Min(paretoExtra, paretoOut.Length);
        bool hasFine = !fineSigKeys.IsEmpty;
        for (int s = 0; s < heapSize; s++)
        {
            int idx = heap[s].Idx;
            if (added < maxAdd)
            {
                if (!TryConsumeTwoLevel(nodeSigs[idx], hasFine ? nodeFineSigs[idx] : 0UL, hasStructHashes ? nodeStructHashes[idx] : 0UL, sigKeys, sigCounts, sigFirstStruct, sigSecondStruct, fineSigKeys, fineSigCounts, sigMask, maxClonesPerSig, maxFineClones))
                    continue;
                marks[idx] = 1;
                selectedLocalIdxDst[added] = idx;
                dst[added++] = bucketNodes[idx];
            }
            else if (extraCount < maxExtra)
            {
                if (GetSigCount(nodeSigs[idx], sigKeys, sigCounts, sigMask) >= maxClonesPerSig
                    || (hasFine && GetSigCount(nodeFineSigs[idx], fineSigKeys, fineSigCounts, sigMask) >= maxFineClones))
                    continue;
                paretoOut[extraCount++] = idx;
            }
            else
            {
                break;
            }
        }
        paretoCount = extraCount;

        return added;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SiftDownHeap<TComparer>(
        Span<TopKHeapEntry> heap,
        int heapSize,
        int startPos,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        TComparer comparer)
        where TComparer : struct, INodeRankComparer
    {
        int pos = startPos;
        while (true)
        {
            int left = (pos << 1) + 1;
            if (left >= heapSize)
                break;
            int worst = pos;
            if (IsBetterFast(heap[worst].Key, heap[worst].Idx, heap[left].Key, heap[left].Idx, bucketNodes, arena, comparer))
                worst = left;
            int right = left + 1;
            if (right < heapSize && IsBetterFast(heap[worst].Key, heap[worst].Idx, heap[right].Key, heap[right].Idx, bucketNodes, arena, comparer))
                worst = right;
            if (worst == pos)
                break;
            (heap[pos], heap[worst]) = (heap[worst], heap[pos]);
            pos = worst;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HeapSigIncrement<TComparer>(
        ulong sig,
        ulong candKey,
        int candIdx,
        ReadOnlySpan<ulong> fastKeys,
        Span<ulong> keys,
        Span<byte> counts,
        Span<int> worstIdx,
        int mask,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        TComparer comparer)
        where TComparer : struct, INodeRankComparer
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
            {
                keys[slot] = sig;
                counts[slot] = 1;
                worstIdx[slot] = candIdx;
                return;
            }
            if (k == sig)
            {
                counts[slot] = (byte)(counts[slot] + 1);
                int prevWorst = worstIdx[slot];
                if (prevWorst >= 0 && IsBetterFast(fastKeys[prevWorst], prevWorst, candKey, candIdx, bucketNodes, arena, comparer))
                    worstIdx[slot] = candIdx;
                return;
            }
            slot = (slot + 1) & mask;
        }
    }

    private static void HeapSigDecrement(
        ulong sig,
        Span<ulong> keys,
        Span<byte> counts,
        Span<int> worstIdx,
        int mask)
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
                return;
            if (k == sig)
                break;
            slot = (slot + 1) & mask;
        }

        byte c = counts[slot];
        if (c > 1)
        {
            counts[slot] = (byte)(c - 1);
            worstIdx[slot] = -1;
            return;
        }

        // Back-shift delete (Knuth Algorithm R) — preserves open-addressed linear probing with zero tombstones.
        int hole = slot;
        int cur = (hole + 1) & mask;
        while (true)
        {
            ulong k = keys[cur];
            if (k == 0UL)
            {
                keys[hole] = 0UL;
                counts[hole] = 0;
                worstIdx[hole] = -1;
                return;
            }

            int home = (int)k & mask;
            if (((hole - home) & mask) < ((cur - home) & mask))
            {
                keys[hole] = k;
                counts[hole] = counts[cur];
                worstIdx[hole] = worstIdx[cur];
                hole = cur;
            }

            cur = (cur + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBetterFast<TComparer>(
        ulong keyA,
        int idxA,
        ulong keyB,
        int idxB,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        TComparer comparer)
        where TComparer : struct, INodeRankComparer
    {
        if (keyA != keyB)
            return keyA < keyB;
        return IsBetterExact(idxA, idxB, bucketNodes, arena, comparer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBetterExact<TComparer>(
        int idxA,
        int idxB,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        TComparer comparer)
        where TComparer : struct, INodeRankComparer
    {
        int idA = bucketNodes[idxA];
        int idB = bucketNodes[idxB];
        ref readonly HotSearchNode a = ref arena.GetRef(idA);
        ref readonly HotSearchNode b = ref arena.GetRef(idB);
        int cmp = comparer.Compare(in a, in b);
        return cmp < 0 || (cmp == 0 && TieBreakDeterministic(in a, idA, in b, idB) < 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PrimaryScore(in HotSearchNode n, bool useRolloutScores)
        => useRolloutScores ? n.EffectiveTurnBoundaryScore() : n.Score;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIrrecoverableTheftNode(in HotSearchNode n)
        => (n.Flags & (HotNodeFlags.TheftEscaped | HotNodeFlags.ForfeitsGold)) != 0
            || (n.IsVictory && n.OutstandingStolen > 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTheft(in HotSearchNode a, in HotSearchNode b)
    {
        bool aEscaped = IsIrrecoverableTheftNode(in a);
        bool bEscaped = IsIrrecoverableTheftNode(in b);
        int cmp = aEscaped.CompareTo(bEscaped);
        if (cmp != 0) return cmp;

        bool aForfeit = (a.Flags & HotNodeFlags.ForfeitsGold) != 0;
        bool bForfeit = (b.Flags & HotNodeFlags.ForfeitsGold) != 0;
        cmp = aForfeit.CompareTo(bForfeit);
        if (cmp != 0) return cmp;

        // Only compare OutstandingStolen when theft loss is already permanent (escaped or terminal victory).
        // Two ongoing non-escaped live branches still have recoverable loot and must rank on kill/HP progress.
        int aPermStolen = aEscaped ? a.OutstandingStolen : 0;
        int bPermStolen = bEscaped ? b.OutstandingStolen : 0;
        return aPermStolen.CompareTo(bPermStolen);
    }

    /// <summary>
    /// Intermediate persistent net HP loss in centi-HP (<c>100 = 1.00 Persistent HP</c>, lower is better),
    /// aligned with <see cref="HotRouteQuality.ComputeNetPersistentHpDeltaCenti"/>:
    /// applies <see cref="HotSearchPolicy.StrategicBossHpRelief"/> scaling (<c>35%</c>/<c>20%</c>, <c>0</c> MaxHp
    /// loss on <see cref="BossHpRelief.RunEnding"/>), <see cref="HotSearchNode.DeathSaveHpRestored"/>, and
    /// <see cref="PostCombatRelicHealProfile"/> strictly without subtracting unconditional post-combat heal
    /// (Burning Blood / Black Blood) on non-victory intermediate nodes (preventing early damage erasure up to 6 HP),
    /// while preserving safe Meat on the Bone threshold preview when targeted.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EffectiveNetHpLossCenti(
        in HotSearchNode n,
        in HpEvalContext ctx)
    {
        int hpScale = HotRouteQuality.PersistentHpScale(ctx.BossHpRelief);
        int deathSaveHp = n.DeathSaveHpRestored > 0 ? n.DeathSaveHpRestored : 0;

        int rawHpLoss;
        if (ctx.InitialPlayerMaxHp > 0)
        {
            int endMaxHp = Math.Max(1, ctx.InitialPlayerMaxHp - n.PlayerMaxHpDelta);
            int projectedHeal = 0;
            if (n.PlayerHp > 0 && ctx.PostCombatRelicHeal.HasAnyHeal)
            {
                if (n.IsVictory)
                {
                    projectedHeal = ctx.PostCombatRelicHeal.MonotoneHealFor(n.PlayerHp, endMaxHp);
                }
                else if (ctx.HasMeatOnTheBoneTarget
                    && n.DeathSaveUseCount == 0
                    && (n.Flags & HotNodeFlags.HasRisk) == 0)
                {
                    int safeFloor = Math.Max(4, Math.Min(12, endMaxHp / 4));
                    if (n.PlayerHp >= safeFloor)
                    {
                        int woundedBonus = ctx.PostCombatRelicHeal.HealFor(n.PlayerHp, endMaxHp)
                            - ctx.PostCombatRelicHeal.MonotoneHealFor(n.PlayerHp, endMaxHp);
                        if (woundedBonus > 0)
                            projectedHeal = woundedBonus;
                    }
                }
                int maxCap = Math.Max(0, endMaxHp - n.PlayerHp);
                if (projectedHeal > maxCap)
                    projectedHeal = maxCap;
            }

            rawHpLoss = (ctx.InitialPlayerHp - n.PlayerHp) + deathSaveHp - projectedHeal;
        }
        else
        {
            // Fallback when default(HotSearchPolicy) is supplied (legacy 9-arg PruneLayer overload).
            rawHpLoss = n.HpLost - n.HpRecovered + deathSaveHp;
        }

        int maxHpDelta = n.PlayerMaxHpDelta;
        int maxHpTermCenti;
        if (maxHpDelta >= 0)
        {
            maxHpTermCenti = ctx.BossHpRelief != BossHpRelief.RunEnding
                ? maxHpDelta * HotSearchConstants.MaxHpLossWeightCenti
                : 0;
        }
        else if (ctx.IgnoreLongTermRewards || ctx.BossHpRelief == BossHpRelief.RunEnding)
        {
            maxHpTermCenti = 0;
        }
        else
        {
            int maxHpGain = -maxHpDelta;
            int feedExcluded = n.FeedCount * ctx.FeedMaxHpPerKill;
            int creditedGain = maxHpGain > feedExcluded ? maxHpGain - feedExcluded : 0;
            maxHpTermCenti = -(creditedGain * HotSearchConstants.MaxHpGainWeightCenti);
        }

        return rawHpLoss * hpScale + maxHpTermCenti
            - n.PotionInventoryCreditHp * HotSearchConstants.HpFixedScale
            + HotRouteQuality.DeathSavePremium(n.DeathSaveUseCount, ctx.InitialPlayerMaxHp) * HotSearchConstants.HpFixedScale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareStrategy(
        in HotSearchNode a,
        in HotSearchNode b,
        bool useRolloutScores,
        bool preserveTheft,
        in HpEvalContext hpCtx)
    {
        int cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0) return cmp;
        cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (cmp != 0) return cmp;
        if (preserveTheft)
        {
            cmp = CompareTheft(in a, in b);
            if (cmp != 0) return cmp;
        }
        cmp = b.StrategyGoalHpCredit.CompareTo(a.StrategyGoalHpCredit);
        if (cmp != 0) return cmp;
        cmp = b.StrategyGoalCount.CompareTo(a.StrategyGoalCount);
        if (cmp != 0) return cmp;
        cmp = a.RelicDistance.CompareTo(b.RelicDistance);
        if (cmp != 0) return cmp;
        int aNetLoss = EffectiveNetHpLossCenti(in a, in hpCtx);
        int bNetLoss = EffectiveNetHpLossCenti(in b, in hpCtx);
        cmp = aNetLoss.CompareTo(bNetLoss);
        if (cmp != 0) return cmp;
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareSurvival(
        in HotSearchNode a,
        in HotSearchNode b,
        bool useRolloutScores,
        bool preserveTheft,
        in HpEvalContext hpCtx,
        bool hasAnyStrategyTargets)
    {
        int cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0) return cmp;
        cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (cmp != 0) return cmp;
        if (preserveTheft)
        {
            cmp = CompareTheft(in a, in b);
            if (cmp != 0) return cmp;
        }
        int aNetLoss = EffectiveNetHpLossCenti(in a, in hpCtx);
        int bNetLoss = EffectiveNetHpLossCenti(in b, in hpCtx);
        if (hasAnyStrategyTargets)
        {
            aNetLoss -= (a.StrategicHpCredit - a.AlchemizeCount * hpCtx.AlchemizeGrowthBudget)
                * HotSearchConstants.HpFixedScale;
            bNetLoss -= (b.StrategicHpCredit - b.AlchemizeCount * hpCtx.AlchemizeGrowthBudget)
                * HotSearchConstants.HpFixedScale;
        }
        cmp = aNetLoss.CompareTo(bNetLoss);
        if (cmp != 0) return cmp;
        int aBuf = a.PlayerHp + a.EffectiveDefense;
        int bBuf = b.PlayerHp + b.EffectiveDefense;
        cmp = bBuf.CompareTo(aBuf);
        if (cmp != 0) return cmp;
        cmp = b.PlayerHp.CompareTo(a.PlayerHp);
        if (cmp != 0) return cmp;
        cmp = a.EnemyHp.CompareTo(b.EnemyHp);
        if (cmp != 0) return cmp;
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTempo(
        in HotSearchNode a,
        in HotSearchNode b,
        bool useRolloutScores,
        bool preserveTheft,
        in HpEvalContext hpCtx)
    {
        int cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0) return cmp;
        cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (cmp != 0) return cmp;
        if (preserveTheft)
        {
            cmp = CompareTheft(in a, in b);
            if (cmp != 0) return cmp;
        }
        int aRem = a.AliveEnemyCount + a.RevivingEnemyCount;
        int bRem = b.AliveEnemyCount + b.RevivingEnemyCount;
        cmp = aRem.CompareTo(bRem);
        if (cmp != 0) return cmp;
        cmp = a.EnemyHp.CompareTo(b.EnemyHp);
        if (cmp != 0) return cmp;
        int aNetLoss = EffectiveNetHpLossCenti(in a, in hpCtx);
        int bNetLoss = EffectiveNetHpLossCenti(in b, in hpCtx);
        cmp = aNetLoss.CompareTo(bNetLoss);
        if (cmp != 0) return cmp;
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareBoardInvestment(
        in HotSearchNode a,
        in HotSearchNode b,
        bool useRolloutScores,
        bool preserveTheft,
        in HpEvalContext hpCtx)
    {
        int cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0) return cmp;
        cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (cmp != 0) return cmp;
        if (preserveTheft)
        {
            cmp = CompareTheft(in a, in b);
            if (cmp != 0) return cmp;
        }
        long aInvest = (long)a.BoardInvestment * 16_000L + (long)a.SetupScore * 18_000L;
        long bInvest = (long)b.BoardInvestment * 16_000L + (long)b.SetupScore * 18_000L;
        cmp = bInvest.CompareTo(aInvest);
        if (cmp != 0) return cmp;
        int aNetLoss = EffectiveNetHpLossCenti(in a, in hpCtx);
        int bNetLoss = EffectiveNetHpLossCenti(in b, in hpCtx);
        cmp = aNetLoss.CompareTo(bNetLoss);
        if (cmp != 0) return cmp;
        cmp = b.SetupScore.CompareTo(a.SetupScore);
        if (cmp != 0) return cmp;
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareOptionality(
        in HotSearchNode a,
        in HotSearchNode b,
        bool useRolloutScores,
        bool isTurnBoundary,
        bool preserveTheft,
        in HpEvalContext hpCtx)
    {
        int cmp = a.DeathSaveUseCount.CompareTo(b.DeathSaveUseCount);
        if (cmp != 0) return cmp;
        cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (cmp != 0) return cmp;
        if (preserveTheft)
        {
            cmp = CompareTheft(in a, in b);
            if (cmp != 0) return cmp;
        }
        if (!isTurnBoundary)
        {
            int aCombo = a.OptionalityScore + a.PlayableHandCount + Math.Min((int)a.Energy, 6);
            int bCombo = b.OptionalityScore + b.PlayableHandCount + Math.Min((int)b.Energy, 6);
            int comboCmp = bCombo.CompareTo(aCombo);
            if (comboCmp != 0) return comboCmp;
        }
        cmp = b.OptionalityScore.CompareTo(a.OptionalityScore);
        if (cmp != 0) return cmp;
        long aInvest = (long)a.BoardInvestment * 16_000L + (long)a.SetupScore * 18_000L;
        long bInvest = (long)b.BoardInvestment * 16_000L + (long)b.SetupScore * 18_000L;
        cmp = bInvest.CompareTo(aInvest);
        if (cmp != 0) return cmp;
        int aNetLoss = EffectiveNetHpLossCenti(in a, in hpCtx);
        int bNetLoss = EffectiveNetHpLossCenti(in b, in hpCtx);
        cmp = aNetLoss.CompareTo(bNetLoss);
        if (cmp != 0) return cmp;
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComparePureRollout(in HotSearchNode a, in HotSearchNode b, bool useRolloutScores, bool preserveTheft)
    {
        int outcome = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
        if (outcome != 0) return outcome;
        bool aHas = a.HasRolloutScore;
        bool bHas = b.HasRolloutScore;
        if (aHas != bHas)
            return bHas.CompareTo(aHas);
        if (aHas)
        {
            int cmp = b.RolloutScore.CompareTo(a.RolloutScore);
            if (cmp != 0) return cmp;
        }
        if (preserveTheft)
        {
            int theftCmp = CompareTheft(in a, in b);
            if (theftCmp != 0) return theftCmp;
        }
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareChoiceLookahead(in HotSearchNode a, in HotSearchNode b, bool useRolloutScores, bool preserveTheft)
    {
        int outcome = b.SearchRank(false, preserveTheft).CompareTo(a.SearchRank(false, preserveTheft));
        if (outcome != 0) return outcome;
        bool aHas = a.HasChoiceLookahead;
        bool bHas = b.HasChoiceLookahead;
        if (aHas != bHas)
            return bHas.CompareTo(aHas);
        if (aHas)
        {
            int cmp = b.RolloutScore.CompareTo(a.RolloutScore);
            if (cmp != 0) return cmp;
        }
        if (preserveTheft)
        {
            int theftCmp = CompareTheft(in a, in b);
            if (theftCmp != 0) return theftCmp;
        }
        return PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDominatedInFullPoolPareto(
        in HotSearchNode candidate,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        ReadOnlySpan<byte> paretoAlive,
        ReadOnlySpan<int> selectedLocalIndices,
        ReadOnlySpan<int> paretoPoolIndices,
        int candidatePoolPos,
        bool useRolloutScores,
        bool allowDeathSaveRescue,
        bool preserveTheft,
        ushort forcedPotionSlotMask,
        bool requireExplicitPotion,
        bool hasPureGrowthTargets,
        bool hasRelicTargets,
        in HpEvalContext hpCtx)
    {
        ushort candRank = candidate.SearchRank(useRolloutScores, preserveTheft);
        int candNetLoss = EffectiveNetHpLossCenti(in candidate, in hpCtx);
        int candRem = candidate.AliveEnemyCount + candidate.RevivingEnemyCount;
        long candPrimary = PrimaryScore(in candidate, useRolloutScores);

        for (int s = 0; s < selectedLocalIndices.Length; s++)
        {
            ref readonly HotSearchNode other = ref arena.GetRef(bucketNodes[selectedLocalIndices[s]]);
            if (DominatesCandidate(
                in other, other.SearchRank(useRolloutScores, preserveTheft), EffectiveNetHpLossCenti(in other, in hpCtx), PrimaryScore(in other, useRolloutScores),
                in candidate, candRank, candNetLoss, candRem, candPrimary,
                allowDeathSaveRescue, preserveTheft, forcedPotionSlotMask, requireExplicitPotion,
                hasPureGrowthTargets, hasRelicTargets))
            {
                return true;
            }
        }

        for (int j = 0; j < paretoPoolIndices.Length; j++)
        {
            if (j == candidatePoolPos || paretoAlive[j] == 0)
                continue;
            ref readonly HotSearchNode other = ref arena.GetRef(bucketNodes[paretoPoolIndices[j]]);
            if (DominatesCandidate(
                in other, other.SearchRank(useRolloutScores, preserveTheft), EffectiveNetHpLossCenti(in other, in hpCtx), PrimaryScore(in other, useRolloutScores),
                in candidate, candRank, candNetLoss, candRem, candPrimary,
                allowDeathSaveRescue, preserveTheft, forcedPotionSlotMask, requireExplicitPotion,
                hasPureGrowthTargets, hasRelicTargets))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DominatesCandidate(
        in HotSearchNode other,
        ushort otherRank,
        int otherNetLoss,
        long otherPrimary,
        in HotSearchNode candidate,
        ushort candRank,
        int candNetLoss,
        int candRem,
        long candPrimary,
        bool allowDeathSaveRescue,
        bool preserveTheft,
        ushort forcedPotionSlotMask,
        bool requireExplicitPotion,
        bool hasPureGrowthTargets,
        bool hasRelicTargets)
    {
        if (otherRank < candRank)
            return false;

        if (allowDeathSaveRescue)
        {
            if (other.DeathSaveUseCount != candidate.DeathSaveUseCount)
                return false;
        }
        else if (other.DeathSaveUseCount > candidate.DeathSaveUseCount)
        {
            return false;
        }

        bool strictlyBetterSpecial = false;

        if (preserveTheft)
        {
            bool otherEscaped = IsIrrecoverableTheftNode(in other);
            bool candEscaped = IsIrrecoverableTheftNode(in candidate);
            bool otherForfeit = (other.Flags & HotNodeFlags.ForfeitsGold) != 0;
            bool candForfeit = (candidate.Flags & HotNodeFlags.ForfeitsGold) != 0;
            int otherPermStolen = otherEscaped ? other.OutstandingStolen : 0;
            int candPermStolen = candEscaped ? candidate.OutstandingStolen : 0;
            if ((otherEscaped && !candEscaped)
                || (otherForfeit && !candForfeit)
                || otherPermStolen > candPermStolen
                || other.OutstandingStolen > candidate.OutstandingStolen)
            {
                return false;
            }
            if ((!otherEscaped && candEscaped)
                || (!otherForfeit && candForfeit)
                || otherPermStolen < candPermStolen)
            {
                strictlyBetterSpecial = true;
            }
        }

        if (forcedPotionSlotMask != 0)
        {
            ushort otherForced = (ushort)(other.PotionMask & forcedPotionSlotMask);
            ushort candForced = (ushort)(candidate.PotionMask & forcedPotionSlotMask);
            if ((otherForced & candForced) != candForced)
                return false;
            if (otherForced != candForced)
                strictlyBetterSpecial = true;
        }

        if (requireExplicitPotion)
        {
            if (candidate.ExplicitPotionCount > 0 && other.ExplicitPotionCount == 0)
                return false;
            if (other.ExplicitPotionCount > 0 && candidate.ExplicitPotionCount == 0)
                strictlyBetterSpecial = true;
        }

        if (otherNetLoss > candNetLoss
            || other.PlayerHp < candidate.PlayerHp
            || other.EffectiveDefense < candidate.EffectiveDefense
            || other.EnemyHp > candidate.EnemyHp)
        {
            return false;
        }

        int otherRem = other.AliveEnemyCount + other.RevivingEnemyCount;
        if (otherRem > candRem
            || other.SetupScore < candidate.SetupScore
            || other.BoardInvestment < candidate.BoardInvestment
            || other.MaxDarkEvoke < candidate.MaxDarkEvoke
            || other.TotalPoisonAndDoom < candidate.TotalPoisonAndDoom
            || other.OptionalityScore < candidate.OptionalityScore
            || other.PlayableHandCount < candidate.PlayableHandCount
            || other.OptionalPaidPotionCount > candidate.OptionalPaidPotionCount
            || other.PotionStrategicCost > candidate.PotionStrategicCost
            || other.PotionInventoryCreditHp < candidate.PotionInventoryCreditHp)
        {
            return false;
        }

        if (hasPureGrowthTargets)
        {
            if (other.GrowthHpCredit < candidate.GrowthHpCredit
                || other.GrowthRewardCount < candidate.GrowthRewardCount)
            {
                return false;
            }
            if (other.GrowthHpCredit > candidate.GrowthHpCredit
                || other.GrowthRewardCount > candidate.GrowthRewardCount)
            {
                strictlyBetterSpecial = true;
            }
        }

        if (hasRelicTargets)
        {
            if ((other.RelicSatisfiedMask & candidate.RelicSatisfiedMask) != candidate.RelicSatisfiedMask)
                return false;
            int otherRelicCredit = other.RelicHpCredit + other.RelicHealingHpCredit;
            int candRelicCredit = candidate.RelicHpCredit + candidate.RelicHealingHpCredit;
            if (otherRelicCredit < candRelicCredit
                || other.RelicSatisfiedPriority < candidate.RelicSatisfiedPriority
                || other.RelicDistance > candidate.RelicDistance)
            {
                return false;
            }
            if (other.RelicSatisfiedMask != candidate.RelicSatisfiedMask
                || otherRelicCredit > candRelicCredit
                || other.RelicSatisfiedPriority > candidate.RelicSatisfiedPriority
                || other.RelicDistance < candidate.RelicDistance)
            {
                strictlyBetterSpecial = true;
            }
        }

        if (otherPrimary < candPrimary)
            return false;

        return strictlyBetterSpecial
            || other.DeathSaveUseCount < candidate.DeathSaveUseCount
            || otherNetLoss < candNetLoss
            || other.PlayerHp > candidate.PlayerHp
            || other.EffectiveDefense > candidate.EffectiveDefense
            || other.EnemyHp < candidate.EnemyHp
            || otherRem < candRem
            || other.SetupScore > candidate.SetupScore
            || other.BoardInvestment > candidate.BoardInvestment
            || other.MaxDarkEvoke > candidate.MaxDarkEvoke
            || other.TotalPoisonAndDoom > candidate.TotalPoisonAndDoom
            || other.OptionalityScore > candidate.OptionalityScore
            || other.PlayableHandCount > candidate.PlayableHandCount
            || other.OptionalPaidPotionCount < candidate.OptionalPaidPotionCount
            || other.PotionInventoryCreditHp > candidate.PotionInventoryCreditHp
            || other.PotionStrategicCost < candidate.PotionStrategicCost
            || otherPrimary > candPrimary;
    }

    /// <summary>
    /// Deterministic SplitMix64 tactical state signature used to cap discard-order permutation clones
    /// without inspecting node IDs or <c>DiscardPile</c> ordering. Guaranteed non-zero (<c>0UL</c> is the
    /// empty-slot sentinel in the open-addressed scratch hash table).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ComputeTacticalSignature(
        in HotSearchNode n,
        bool hasPureGrowthTargets,
        bool hasRelicTargets,
        bool preserveTheft)
    {
        unchecked
        {
            ulong w0 = (ulong)n.Turn
                | ((ulong)n.PotionMask << 8)
                | ((ulong)n.PotionCount << 24)
                | ((ulong)n.DeathSaveUseCount << 32)
                | ((ulong)n.AliveEnemyCount << 40)
                | ((ulong)n.RevivingEnemyCount << 48)
                | ((ulong)n.Energy << 56);
            ulong w1 = (ulong)(uint)n.HpLost | ((ulong)(uint)n.HpRecovered << 32);
            ulong w2 = (ulong)(uint)n.PlayerHp | ((ulong)(uint)n.EnemyHp << 32);
            ulong w3 = (ulong)(ushort)n.PlayerMaxHpDelta
                | ((ulong)(ushort)n.EffectiveDefense << 16)
                | ((ulong)(ushort)n.OptionalityScore << 32)
                | ((ulong)n.PlayableHandCount << 48);
            ulong w4 = (ulong)(uint)n.SetupScore | ((ulong)(uint)n.BoardInvestment << 32);
            ulong w5 = (ulong)(uint)n.MaxDarkEvoke | ((ulong)(uint)n.TotalPoisonAndDoom << 32);

            ulong h = 0xD1B54A32D192ED03UL;
            h = SplitMix64(h ^ w0);
            h = SplitMix64(h ^ w1);
            h = SplitMix64(h ^ w2);
            h = SplitMix64(h ^ w3);
            h = SplitMix64(h ^ w4);
            h = SplitMix64(h ^ w5);
            if (preserveTheft)
            {
                ulong wTheft = (ulong)(ushort)n.OutstandingStolen
                    | ((n.Flags & HotNodeFlags.ForfeitsGold) != 0 ? (1UL << 16) : 0UL)
                    | (IsIrrecoverableTheftNode(in n) ? (1UL << 17) : 0UL);
                h = SplitMix64(h ^ wTheft);
            }
            if (hasPureGrowthTargets)
            {
                ulong wGrowth = (ulong)(uint)n.GrowthHpCredit
                    | ((ulong)n.GrowthRewardCount << 32)
                    | ((ulong)n.AlchemizeCount << 48)
                    | ((ulong)n.FeedCount << 40);
                h = SplitMix64(h ^ wGrowth);
            }
            if (hasRelicTargets)
            {
                ulong wRelic = (ulong)n.RelicSatisfiedMask
                    | ((ulong)n.RelicDistance << 16)
                    | ((ulong)n.RelicSatisfiedPriority << 32)
                    | ((ulong)(ushort)n.RelicHpCredit << 48);
                h = SplitMix64(h ^ wRelic);
            }
            return h == 0UL ? 1UL : h;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SplitMix64(ulong x)
    {
        unchecked
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeSigTableSize(int cap)
    {
        long target = Math.Max(64L, (long)cap * 4L);
        int size = 64;
        while (size < target && size < (1 << 30))
            size <<= 1;
        return size;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetSigCount(ulong sig, ReadOnlySpan<ulong> keys, ReadOnlySpan<byte> counts, int mask)
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
                return 0;
            if (k == sig)
                return counts[slot];
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ComputeFineTacticalSignature(ulong coarseSig, in HotSearchNode n)
    {
        unchecked
        {
            ulong wStruct = (ulong)n.EnemyDistSig | ((ulong)n.DeckStructSig << 32);
            if (wStruct == 0UL)
                return coarseSig;
            ulong h = SplitMix64(coarseSig ^ wStruct);
            return h == 0UL ? 1UL : h;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeTwoLevel(
        ulong coarseSig,
        ulong fineSig,
        ulong structHash,
        Span<ulong> coarseKeys,
        Span<byte> coarseCounts,
        Span<ulong> firstStruct,
        Span<ulong> secondStruct,
        Span<ulong> fineKeys,
        Span<byte> fineCounts,
        int mask,
        byte maxCoarse,
        byte maxFine)
    {
        if (fineKeys.IsEmpty)
            return TryConsumeSig(coarseSig, structHash, coarseKeys, coarseCounts, firstStruct, secondStruct, mask, maxCoarse);
        if (GetSigCount(coarseSig, coarseKeys, coarseCounts, mask) >= maxCoarse)
            return false;
        if (structHash != 0UL && IsStructuralDuplicateInSelected(coarseSig, structHash, coarseKeys, coarseCounts, firstStruct, secondStruct, mask))
            return false;
        if (GetSigCount(fineSig, fineKeys, fineCounts, mask) >= maxFine)
            return false;
        if (!TryConsumeSig(coarseSig, structHash, coarseKeys, coarseCounts, firstStruct, secondStruct, mask, maxCoarse))
            return false;
        TryConsumeSimpleSig(fineSig, fineKeys, fineCounts, mask, maxFine);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeSimpleSig(ulong sig, Span<ulong> keys, Span<byte> counts, int mask, byte maxClones)
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
            {
                keys[slot] = sig;
                counts[slot] = 1;
                return true;
            }
            if (k == sig)
            {
                byte c = counts[slot];
                if (c >= maxClones)
                    return false;
                counts[slot] = (byte)(c + 1);
                return true;
            }
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStructuralDuplicateInSelected(
        ulong sig,
        ulong structHash,
        ReadOnlySpan<ulong> keys,
        ReadOnlySpan<byte> counts,
        ReadOnlySpan<ulong> firstStruct,
        ReadOnlySpan<ulong> secondStruct,
        int mask)
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
                return false;
            if (k == sig)
            {
                byte c = counts[slot];
                if (c == 0)
                    return false;
                return firstStruct[slot] == structHash || (c >= 2 && secondStruct[slot] == structHash);
            }
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeSig(
        ulong sig,
        ulong structHash,
        Span<ulong> keys,
        Span<byte> counts,
        Span<ulong> firstStruct,
        Span<ulong> secondStruct,
        int mask,
        byte maxClones)
    {
        int slot = (int)sig & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
            {
                keys[slot] = sig;
                counts[slot] = 1;
                firstStruct[slot] = structHash;
                secondStruct[slot] = 0UL;
                return true;
            }
            if (k == sig)
            {
                byte c = counts[slot];
                if (c >= maxClones)
                    return false;
                if (structHash != 0UL)
                {
                    if (firstStruct[slot] == structHash || (c >= 2 && secondStruct[slot] == structHash))
                        return false;
                    if (c == 1)
                        secondStruct[slot] = structHash;
                }
                counts[slot] = (byte)(c + 1);
                return true;
            }
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryInsertUniqueHash(ulong hash, Span<ulong> keys, int mask)
    {
        int slot = (int)hash & mask;
        while (true)
        {
            ulong k = keys[slot];
            if (k == 0UL)
            {
                keys[slot] = hash;
                return true;
            }
            if (k == hash)
                return false;
            slot = (slot + 1) & mask;
        }
    }

    private readonly struct PrimaryScoreNodeComparer(HotNodeArena arena, bool useRolloutScores, bool preserveTheft) : IComparer<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int aId, int bId)
        {
            ref readonly HotSearchNode a = ref arena.GetRef(aId);
            ref readonly HotSearchNode b = ref arena.GetRef(bId);
            int cmp = b.SearchRank(useRolloutScores, preserveTheft).CompareTo(a.SearchRank(useRolloutScores, preserveTheft));
            if (cmp != 0) return cmp;
            cmp = PrimaryScore(in b, useRolloutScores).CompareTo(PrimaryScore(in a, useRolloutScores));
            return cmp != 0 ? cmp : TieBreakDeterministic(in a, aId, in b, bId);
        }
    }

    private readonly struct PrimarySortKeyComparer(HotNodeArena arena) : IComparer<PrimarySortKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(PrimarySortKey a, PrimarySortKey b)
        {
            int cmp = b.Rank.CompareTo(a.Rank);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return TieBreakDeterministic(in arena.GetRef(a.NodeId), a.NodeId, in arena.GetRef(b.NodeId), b.NodeId);
        }
    }

    private void BucketCountWorker(int w)
    {
        int count = _jobCount;
        int wCount = _jobWorkers;
        int start = (int)((long)w * count / wCount);
        int end = (int)((long)(w + 1) * count / wCount);
        HotNodeArena arena = _jobArena;
        int[] srcIds = _jobSourceIds;
        byte[] candBuckets = _selectedMarks;
        PrimarySortKey[] sortKeys = _sortKeys;
        bool useRollout = _jobUseRolloutScores;
        bool preserveTheft = _jobPreserveTheft;
        int c0 = 0, c1 = 0, c2 = 0, c3 = 0;
        byte anyDs = 0;
        for (int i = start; i < end; i++)
        {
            int id = srcIds[i];
            ref readonly HotSearchNode node = ref arena.GetRef(id);
            int b = ComputePotionBucketIndex(in node);
            candBuckets[i] = (byte)b;
            switch (b)
            {
                case 0: c0++; break;
                case 1: c1++; break;
                case 2: c2++; break;
                default: c3++; break;
            }
            if (node.DeathSaveUseCount != 0)
                anyDs = 1;
            sortKeys[i] = new PrimarySortKey
            {
                Score = PrimaryScore(in node, useRollout),
                NodeId = id,
                Rank = node.SearchRank(useRollout, preserveTheft),
            };
        }
        int wBase = w * MaxPotionBuckets;
        _workerBucketCounts[wBase] = c0;
        _workerBucketCounts[wBase + 1] = c1;
        _workerBucketCounts[wBase + 2] = c2;
        _workerBucketCounts[wBase + 3] = c3;
        _workerGatherFlags[w * 4] = anyDs;
    }

    private void SortKeyWorker(int w)
    {
        int count = _jobCount;
        int wCount = _jobWorkers;
        int start = (int)((long)w * count / wCount);
        int end = (int)((long)(w + 1) * count / wCount);
        HotNodeArena arena = _jobArena;
        int[] srcIds = _jobSourceIds;
        int offset = _jobSourceOffset;
        PrimarySortKey[] sortKeys = _sortKeys;
        bool useRollout = _jobUseRolloutScores;
        bool preserveTheft = _jobPreserveTheft;
        for (int i = start; i < end; i++)
        {
            int id = srcIds[offset + i];
            ref readonly HotSearchNode node = ref arena.GetRef(id);
            sortKeys[i] = new PrimarySortKey
            {
                Score = PrimaryScore(in node, useRollout),
                NodeId = id,
                Rank = node.SearchRank(useRollout, preserveTheft),
            };
        }
    }

    private void GatherWorker(int w)
    {
        int count = _jobCount;
        int wCount = _jobWorkers;
        int start = (int)((long)w * count / wCount);
        int end = (int)((long)(w + 1) * count / wCount);
        GatherBucketRange(
            start, end, _jobSourceOffset, _jobSourceIds, _jobArena,
            _jobUseTwoLevel, _jobUseRolloutScores, _jobIsTurnBoundary,
            _jobHasPureGrowth, _jobHasRelic, _jobHasAnyStrategy, _jobPreserveTheft, in _jobHpCtx,
            out bool localRollout, out bool localChoiceLa, out bool localAnyStruct);
        int fBase = w * 4;
        _workerGatherFlags[fBase] = localRollout ? (byte)1 : (byte)0;
        _workerGatherFlags[fBase + 1] = localChoiceLa ? (byte)1 : (byte)0;
        _workerGatherFlags[fBase + 2] = localAnyStruct ? (byte)1 : (byte)0;
    }

    private void GatherBucketRange(
        int start,
        int end,
        int bucketOffset,
        int[] bucketBuffer,
        HotNodeArena arena,
        bool useTwoLevel,
        bool useRolloutScores,
        bool isTurnBoundary,
        bool hasPureGrowth,
        bool hasRelic,
        bool hasAnyStrategy,
        bool preserveTheft,
        in HpEvalContext hpCtx,
        out bool hasRolloutCandidates,
        out bool hasChoiceLookaheadCandidates,
        out bool anyStructHash)
    {
        ulong[] survKeys = _survKeys;
        ulong[] tempoKeys = _tempoKeys;
        ulong[] investKeys = _investKeys;
        ulong[] optKeys = _optKeys;
        ulong[] nodeSigs = _nodeSigs;
        ulong[] nodeFineSigs = _nodeFineSigs;
        ulong[] nodeStructHashes = _nodeStructHashes;
        int alchemizeGrowthBudget = hpCtx.AlchemizeGrowthBudget;

        hasRolloutCandidates = false;
        hasChoiceLookaheadCandidates = false;
        anyStructHash = false;

        for (int i = start; i < end; i++)
        {
            ref readonly HotSearchNode n = ref arena.GetRef(bucketBuffer[bucketOffset + i]);
            if (useRolloutScores && n.HasRolloutScore)
                hasRolloutCandidates = true;
            else if (!isTurnBoundary && n.HasChoiceLookahead)
                hasChoiceLookaheadCandidates = true;

            ulong coarse = ComputeTacticalSignature(in n, hasPureGrowth, hasRelic, preserveTheft);
            nodeSigs[i] = coarse;
            if (useTwoLevel)
                nodeFineSigs[i] = ComputeFineTacticalSignature(coarse, in n);

            ulong sh = n.StructuralHash;
            if (sh != 0UL)
            {
                if (!anyStructHash)
                {
                    if (i > start)
                        Array.Clear(nodeStructHashes, start, i - start);
                    anyStructHash = true;
                }
                nodeStructHashes[i] = sh;
            }
            else if (anyStructHash)
            {
                nodeStructHashes[i] = 0UL;
            }

            ushort rank = n.SearchRank(useRolloutScores, preserveTheft);
            int netLoss = EffectiveNetHpLossCenti(in n, in hpCtx);
            long scaledInvest = (long)n.BoardInvestment * 8L + (long)n.SetupScore * 9L;
            int survNetLoss = hasAnyStrategy
                ? netLoss - (n.StrategicHpCredit - n.AlchemizeCount * alchemizeGrowthBudget) * HotSearchConstants.HpFixedScale
                : netLoss;

            ulong pfx = BuildCommonPrefix64(n.DeathSaveUseCount, rank, in n, preserveTheft, out bool stopLower);
            if (stopLower)
            {
                survKeys[i] = pfx;
                tempoKeys[i] = pfx;
                investKeys[i] = pfx;
                optKeys[i] = pfx;
            }
            else
            {
                long primary = PrimaryScore(in n, useRolloutScores);
                survKeys[i] = pfx | PackSurvivalPayload58(survNetLoss, n.PlayerHp + n.EffectiveDefense, n.PlayerHp, n.EnemyHp, primary);
                tempoKeys[i] = pfx | PackTempoPayload58((uint)(n.AliveEnemyCount + n.RevivingEnemyCount), n.EnemyHp, netLoss, primary);
                investKeys[i] = pfx | PackBoardInvestmentPayload58(scaledInvest, netLoss, n.SetupScore, primary);
                optKeys[i] = pfx | PackOptionalityPayload58(isTurnBoundary, n.OptionalityScore, n.PlayableHandCount, n.Energy, scaledInvest, netLoss, primary);
            }
        }
    }

    private void PartialSortByPrimaryScoreDeterministic(
        Span<int> nodeIds,
        HotNodeArena arena,
        bool useRolloutScores,
        bool preserveTheft,
        int prefixK,
        int[]? sourceArray = null,
        int sourceOffset = 0,
        bool sortKeysPrebuilt = false)
    {
        int n = nodeIds.Length;
        if (n <= 1)
            return;
        if (prefixK >= n)
        {
            SortByPrimaryScoreDeterministic(nodeIds, arena, useRolloutScores, preserveTheft, sourceArray, sourceOffset, sortKeysPrebuilt);
            return;
        }

        if (!sortKeysPrebuilt && _sortKeys.Length < n)
        {
            int next = Math.Max(64, _sortKeys.Length);
            while (next < n)
                next <<= 1;
            if (_sortKeys.Length > 0)
                ArrayPool<PrimarySortKey>.Shared.Return(_sortKeys, clearArray: false);
            _sortKeys = ArrayPool<PrimarySortKey>.Shared.Rent(next);
        }

        Span<PrimarySortKey> sortKeys = _sortKeys.AsSpan(0, n);
        if (!sortKeysPrebuilt)
        {
            if (sourceArray != null && _workers != null && _workerDop > 1 && n >= 512)
            {
                int wCount = Math.Min(_workerDop, n >> 7);
                _jobArena = arena;
                _jobSourceIds = sourceArray;
                _jobSourceOffset = sourceOffset;
                _jobCount = n;
                _jobWorkers = wCount;
                _jobUseRolloutScores = useRolloutScores;
                _jobPreserveTheft = preserveTheft;
                _workers.Run(wCount, _sortKeyWorker);
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    int id = nodeIds[i];
                    ref readonly HotSearchNode node = ref arena.GetRef(id);
                    sortKeys[i] = new PrimarySortKey
                    {
                        Score = PrimaryScore(in node, useRolloutScores),
                        NodeId = id,
                        Rank = node.SearchRank(useRolloutScores, preserveTheft),
                    };
                }
            }
        }

        PrimarySortKeyComparer comparer = new(arena);
        IntroSelect(sortKeys, prefixK, comparer);
        IntroSort(sortKeys[..prefixK], comparer);
        for (int i = 0; i < n; i++)
            nodeIds[i] = sortKeys[i].NodeId;
    }

    private void BuildSortedTailOrder(
        int sortedPrefix,
        int count,
        ReadOnlySpan<int> bucketNodes,
        HotNodeArena arena,
        bool useRolloutScores,
        bool preserveTheft,
        Span<int> tailOrder)
    {
        int tailLen = count - sortedPrefix;
        if (tailLen <= 0)
            return;

        if (_sortKeys.Length < tailLen)
        {
            int next = Math.Max(64, _sortKeys.Length);
            while (next < tailLen)
                next <<= 1;
            if (_sortKeys.Length > 0)
                ArrayPool<PrimarySortKey>.Shared.Return(_sortKeys, clearArray: false);
            _sortKeys = ArrayPool<PrimarySortKey>.Shared.Rent(next);
        }

        // Reuse _sortKeys with NodeId storing the local index (sortedPrefix..count-1).
        Span<PrimarySortKey> tailKeys = _sortKeys.AsSpan(0, tailLen);
        for (int t = 0; t < tailLen; t++)
        {
            int idx = sortedPrefix + t;
            ref readonly HotSearchNode node = ref arena.GetRef(bucketNodes[idx]);
            tailKeys[t] = new PrimarySortKey
            {
                Score = PrimaryScore(in node, useRolloutScores),
                NodeId = idx,
                Rank = node.SearchRank(useRolloutScores, preserveTheft),
            };
        }
        IntroSortTailKeys(tailKeys, bucketNodes, arena);
        for (int t = 0; t < tailLen; t++)
            tailOrder[t] = tailKeys[t].NodeId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTailKey(in PrimarySortKey a, in PrimarySortKey b, ReadOnlySpan<int> bucketNodes, HotNodeArena arena)
    {
        int cmp = b.Rank.CompareTo(a.Rank);
        if (cmp != 0) return cmp;
        cmp = b.Score.CompareTo(a.Score);
        if (cmp != 0) return cmp;
        int idA = bucketNodes[a.NodeId];
        int idB = bucketNodes[b.NodeId];
        return TieBreakDeterministic(in arena.GetRef(idA), idA, in arena.GetRef(idB), idB);
    }

    private static void IntroSortTailKeys(Span<PrimarySortKey> keys, ReadOnlySpan<int> bucketNodes, HotNodeArena arena)
    {
        if (keys.Length <= 1)
            return;
        IntroSortTailCore(keys, 2 * (BitOperations.Log2((uint)keys.Length) + 1), bucketNodes, arena);
    }

    private static void IntroSortTailCore(Span<PrimarySortKey> keys, int depthLimit, ReadOnlySpan<int> bucketNodes, HotNodeArena arena)
    {
        while (keys.Length > 16)
        {
            if (depthLimit == 0)
            {
                int n = keys.Length;
                for (int i = (n >> 1) - 1; i >= 0; i--)
                    HeapSortTailSiftDown(keys, i, n, bucketNodes, arena);
                for (int end = n - 1; end > 0; end--)
                {
                    (keys[0], keys[end]) = (keys[end], keys[0]);
                    HeapSortTailSiftDown(keys, 0, end, bucketNodes, arena);
                }
                return;
            }
            depthLimit--;
            int hi = keys.Length - 1;
            int mid = hi >> 1;
            if (CompareTailKey(in keys[mid], in keys[0], bucketNodes, arena) < 0) (keys[0], keys[mid]) = (keys[mid], keys[0]);
            if (CompareTailKey(in keys[hi], in keys[0], bucketNodes, arena) < 0) (keys[0], keys[hi]) = (keys[hi], keys[0]);
            if (CompareTailKey(in keys[hi], in keys[mid], bucketNodes, arena) < 0) (keys[mid], keys[hi]) = (keys[hi], keys[mid]);
            PrimarySortKey pivot = keys[mid];
            (keys[mid], keys[hi - 1]) = (keys[hi - 1], keys[mid]);
            int left = 0;
            int right = hi - 1;
            while (true)
            {
                while (CompareTailKey(in keys[++left], in pivot, bucketNodes, arena) < 0) { }
                while (CompareTailKey(in pivot, in keys[--right], bucketNodes, arena) < 0) { }
                if (left >= right)
                    break;
                (keys[left], keys[right]) = (keys[right], keys[left]);
            }
            (keys[left], keys[hi - 1]) = (keys[hi - 1], keys[left]);
            Span<PrimarySortKey> lSlice = keys[..left];
            Span<PrimarySortKey> rSlice = keys[(left + 1)..];
            if (lSlice.Length < rSlice.Length)
            {
                IntroSortTailCore(lSlice, depthLimit, bucketNodes, arena);
                keys = rSlice;
            }
            else
            {
                IntroSortTailCore(rSlice, depthLimit, bucketNodes, arena);
                keys = lSlice;
            }
        }
        for (int i = 1; i < keys.Length; i++)
        {
            PrimarySortKey key = keys[i];
            int j = i - 1;
            while (j >= 0 && CompareTailKey(in key, in keys[j], bucketNodes, arena) < 0)
            {
                keys[j + 1] = keys[j];
                j--;
            }
            keys[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HeapSortTailSiftDown(Span<PrimarySortKey> keys, int root, int count, ReadOnlySpan<int> bucketNodes, HotNodeArena arena)
    {
        int i = root;
        while (true)
        {
            int left = (i << 1) + 1;
            if (left >= count)
                break;
            int maxChild = left;
            int right = left + 1;
            if (right < count && CompareTailKey(in keys[maxChild], in keys[right], bucketNodes, arena) < 0)
                maxChild = right;
            if (CompareTailKey(in keys[i], in keys[maxChild], bucketNodes, arena) >= 0)
                break;
            (keys[i], keys[maxChild]) = (keys[maxChild], keys[i]);
            i = maxChild;
        }
    }

    private static void IntroSelect<T, TComparer>(Span<T> keys, int k, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        int lo = 0;
        int hi = keys.Length;
        int depthLimit = 2 * (BitOperations.Log2((uint)keys.Length) + 1);
        while (hi - lo > 16)
        {
            if (depthLimit == 0)
            {
                HeapSort(keys.Slice(lo, hi - lo), comparer);
                return;
            }
            depthLimit--;
            int p = lo + PartitionMedianOfThree(keys.Slice(lo, hi - lo), comparer);
            if (p == k)
                return;
            if (k < p)
                hi = p;
            else
                lo = p + 1;
        }
        InsertionSort(keys.Slice(lo, hi - lo), comparer);
    }

    private void SortByPrimaryScoreDeterministic(
        Span<int> nodeIds,
        HotNodeArena arena,
        bool useRolloutScores,
        bool preserveTheft,
        int[]? sourceArray = null,
        int sourceOffset = 0,
        bool sortKeysPrebuilt = false)
    {
        int n = nodeIds.Length;
        if (n <= 1)
            return;

        if (!sortKeysPrebuilt && _sortKeys.Length < n)
        {
            int next = Math.Max(64, _sortKeys.Length);
            while (next < n)
                next <<= 1;
            if (_sortKeys.Length > 0)
                ArrayPool<PrimarySortKey>.Shared.Return(_sortKeys, clearArray: false);
            _sortKeys = ArrayPool<PrimarySortKey>.Shared.Rent(next);
        }

        Span<PrimarySortKey> sortKeys = _sortKeys.AsSpan(0, n);
        if (!sortKeysPrebuilt)
        {
            if (sourceArray != null && _workers != null && _workerDop > 1 && n >= 512)
            {
                int wCount = Math.Min(_workerDop, n >> 7);
                _jobArena = arena;
                _jobSourceIds = sourceArray;
                _jobSourceOffset = sourceOffset;
                _jobCount = n;
                _jobWorkers = wCount;
                _jobUseRolloutScores = useRolloutScores;
                _jobPreserveTheft = preserveTheft;
                _workers.Run(wCount, _sortKeyWorker);
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    int id = nodeIds[i];
                    ref readonly HotSearchNode node = ref arena.GetRef(id);
                    sortKeys[i] = new PrimarySortKey
                    {
                        Score = PrimaryScore(in node, useRolloutScores),
                        NodeId = id,
                        Rank = node.SearchRank(useRolloutScores, preserveTheft),
                    };
                }
            }
        }

        IntroSort(sortKeys, new PrimarySortKeyComparer(arena));
        for (int i = 0; i < n; i++)
            nodeIds[i] = sortKeys[i].NodeId;
    }

    private static void IntroSort<T, TComparer>(Span<T> keys, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        if (keys.Length <= 1)
            return;
        IntroSortCore(keys, 2 * (BitOperations.Log2((uint)keys.Length) + 1), comparer);
    }

    private static void IntroSortCore<T, TComparer>(Span<T> keys, int depthLimit, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        while (keys.Length > 16)
        {
            if (depthLimit == 0)
            {
                HeapSort(keys, comparer);
                return;
            }
            depthLimit--;

            int p = PartitionMedianOfThree(keys, comparer);
            Span<T> left = keys[..p];
            Span<T> right = keys[(p + 1)..];
            if (left.Length < right.Length)
            {
                IntroSortCore(left, depthLimit, comparer);
                keys = right;
            }
            else
            {
                IntroSortCore(right, depthLimit, comparer);
                keys = left;
            }
        }
        InsertionSort(keys, comparer);
    }

    private static int PartitionMedianOfThree<T, TComparer>(Span<T> keys, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        int hi = keys.Length - 1;
        int mid = hi >> 1;
        if (comparer.Compare(keys[mid], keys[0]) < 0) (keys[0], keys[mid]) = (keys[mid], keys[0]);
        if (comparer.Compare(keys[hi], keys[0]) < 0) (keys[0], keys[hi]) = (keys[hi], keys[0]);
        if (comparer.Compare(keys[hi], keys[mid]) < 0) (keys[mid], keys[hi]) = (keys[hi], keys[mid]);

        T pivot = keys[mid];
        (keys[mid], keys[hi - 1]) = (keys[hi - 1], keys[mid]);
        int left = 0;
        int right = hi - 1;
        while (true)
        {
            while (comparer.Compare(keys[++left], pivot) < 0) { }
            while (comparer.Compare(pivot, keys[--right]) < 0) { }
            if (left >= right)
                break;
            (keys[left], keys[right]) = (keys[right], keys[left]);
        }
        (keys[left], keys[hi - 1]) = (keys[hi - 1], keys[left]);
        return left;
    }

    private static void HeapSort<T, TComparer>(Span<T> keys, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        int n = keys.Length;
        for (int i = (n >> 1) - 1; i >= 0; i--)
            HeapSortSiftDown(keys, i, n, comparer);
        for (int end = n - 1; end > 0; end--)
        {
            (keys[0], keys[end]) = (keys[end], keys[0]);
            HeapSortSiftDown(keys, 0, end, comparer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HeapSortSiftDown<T, TComparer>(Span<T> keys, int root, int count, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        int i = root;
        while (true)
        {
            int left = (i << 1) + 1;
            if (left >= count)
                break;
            int maxChild = left;
            int right = left + 1;
            if (right < count && comparer.Compare(keys[maxChild], keys[right]) < 0)
                maxChild = right;
            if (comparer.Compare(keys[i], keys[maxChild]) >= 0)
                break;
            (keys[i], keys[maxChild]) = (keys[maxChild], keys[i]);
            i = maxChild;
        }
    }

    private static void InsertionSort<T, TComparer>(Span<T> keys, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        for (int i = 1; i < keys.Length; i++)
        {
            T key = keys[i];
            int j = i - 1;
            while (j >= 0 && comparer.Compare(key, keys[j]) < 0)
            {
                keys[j + 1] = keys[j];
                j--;
            }
            keys[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TieBreakDeterministic(in HotSearchNode a, int aId, in HotSearchNode b, int bId)
    {
        int cmp = a.HpLost.CompareTo(b.HpLost);
        if (cmp != 0) return cmp;
        cmp = a.EnemyHp.CompareTo(b.EnemyHp);
        if (cmp != 0) return cmp;
        if (a.HasChoiceLookahead != b.HasChoiceLookahead)
            return b.HasChoiceLookahead.CompareTo(a.HasChoiceLookahead);
        if (a.HasChoiceLookahead)
        {
            cmp = b.RolloutScore.CompareTo(a.RolloutScore);
            if (cmp != 0) return cmp;
        }
        cmp = a.Hash.Lo.CompareTo(b.Hash.Lo);
        if (cmp != 0) return cmp;
        cmp = a.Hash.Hi.CompareTo(b.Hash.Hi);
        if (cmp != 0) return cmp;
        return aId.CompareTo(bId);
    }

    private readonly struct BaseScoreNodeComparer(HotNodeArena arena) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            int cmp = arena.GetRef(y).SearchRank(false).CompareTo(arena.GetRef(x).SearchRank(false));
            if (cmp != 0) return cmp;
            cmp = arena.GetRef(y).Score.CompareTo(arena.GetRef(x).Score);
            return cmp != 0 ? cmp : x.CompareTo(y);
        }
    }

    internal void PrepareMember(int candidates, int maxQuota)
        => EnsureCapacity(candidates, maxQuota);

    private void EnsureCapacity(int required, int maxQuota)
    {
        if (required > _capacity)
        {
            int next = _capacity > 0 ? _capacity : 64;
            while (next < required)
                next <<= 1;

            if (_bucketBuffer.Length > 0)
                ArrayPool<int>.Shared.Return(_bucketBuffer, clearArray: false);
            if (_selectedLocalIndices.Length > 0)
                ArrayPool<int>.Shared.Return(_selectedLocalIndices, clearArray: false);
            if (_tailOrder.Length > 0)
                ArrayPool<int>.Shared.Return(_tailOrder, clearArray: false);
            if (_sortKeys.Length > 0)
                ArrayPool<PrimarySortKey>.Shared.Return(_sortKeys, clearArray: false);
            if (_heapEntries.Length > 0)
                ArrayPool<TopKHeapEntry>.Shared.Return(_heapEntries, clearArray: false);
            if (_survKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_survKeys, clearArray: false);
            if (_tempoKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_tempoKeys, clearArray: false);
            if (_investKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_investKeys, clearArray: false);
            if (_optKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_optKeys, clearArray: false);
            if (_auxKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_auxKeys, clearArray: false);
            if (_selDom.Length > 0)
                ArrayPool<ParetoDomKey>.Shared.Return(_selDom, clearArray: false);
            if (_selectedMarks.Length > 0)
                ArrayPool<byte>.Shared.Return(_selectedMarks, clearArray: false);
            if (_nodeSigs.Length > 0)
                ArrayPool<ulong>.Shared.Return(_nodeSigs, clearArray: false);
            if (_nodeFineSigs.Length > 0)
                ArrayPool<ulong>.Shared.Return(_nodeFineSigs, clearArray: false);
            if (_nodeStructHashes.Length > 0)
                ArrayPool<ulong>.Shared.Return(_nodeStructHashes, clearArray: false);

            _bucketBuffer = ArrayPool<int>.Shared.Rent(next);
            _selectedLocalIndices = ArrayPool<int>.Shared.Rent(next);
            _tailOrder = ArrayPool<int>.Shared.Rent(next);
            _sortKeys = ArrayPool<PrimarySortKey>.Shared.Rent(next);
            _heapEntries = ArrayPool<TopKHeapEntry>.Shared.Rent(next);
            _survKeys = ArrayPool<ulong>.Shared.Rent(next);
            _tempoKeys = ArrayPool<ulong>.Shared.Rent(next);
            _investKeys = ArrayPool<ulong>.Shared.Rent(next);
            _optKeys = ArrayPool<ulong>.Shared.Rent(next);
            _auxKeys = ArrayPool<ulong>.Shared.Rent(next);
            _selDom = ArrayPool<ParetoDomKey>.Shared.Rent(next);
            _selectedMarks = ArrayPool<byte>.Shared.Rent(next);
            _nodeSigs = ArrayPool<ulong>.Shared.Rent(next);
            _nodeFineSigs = ArrayPool<ulong>.Shared.Rent(next);
            _nodeStructHashes = ArrayPool<ulong>.Shared.Rent(next);
            _capacity = next;
        }

        int requiredSigTable = ComputeSigTableSize(maxQuota + PerNicheParetoTopK);
        if (requiredSigTable > _sigCapacity)
        {
            if (_sigKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_sigKeys, clearArray: false);
            if (_sigCounts.Length > 0)
                ArrayPool<byte>.Shared.Return(_sigCounts, clearArray: false);
            if (_sigFirstStruct.Length > 0)
                ArrayPool<ulong>.Shared.Return(_sigFirstStruct, clearArray: false);
            if (_sigSecondStruct.Length > 0)
                ArrayPool<ulong>.Shared.Return(_sigSecondStruct, clearArray: false);
            if (_fineSigKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_fineSigKeys, clearArray: false);
            if (_fineSigCounts.Length > 0)
                ArrayPool<byte>.Shared.Return(_fineSigCounts, clearArray: false);
            if (_heapSigKeys.Length > 0)
                ArrayPool<ulong>.Shared.Return(_heapSigKeys, clearArray: false);
            if (_heapSigCounts.Length > 0)
                ArrayPool<byte>.Shared.Return(_heapSigCounts, clearArray: false);
            if (_heapSigWorstIdx.Length > 0)
                ArrayPool<int>.Shared.Return(_heapSigWorstIdx, clearArray: false);

            _sigKeys = ArrayPool<ulong>.Shared.Rent(requiredSigTable);
            _sigCounts = ArrayPool<byte>.Shared.Rent(requiredSigTable);
            _sigFirstStruct = ArrayPool<ulong>.Shared.Rent(requiredSigTable);
            _sigSecondStruct = ArrayPool<ulong>.Shared.Rent(requiredSigTable);
            _fineSigKeys = ArrayPool<ulong>.Shared.Rent(requiredSigTable);
            _fineSigCounts = ArrayPool<byte>.Shared.Rent(requiredSigTable);
            _heapSigKeys = ArrayPool<ulong>.Shared.Rent(requiredSigTable);
            _heapSigCounts = ArrayPool<byte>.Shared.Rent(requiredSigTable);
            _heapSigWorstIdx = ArrayPool<int>.Shared.Rent(requiredSigTable);
            _sigCapacity = requiredSigTable;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_bucketBuffer.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_bucketBuffer, clearArray: false);
            _bucketBuffer = [];
        }
        if (_selectedLocalIndices.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_selectedLocalIndices, clearArray: false);
            _selectedLocalIndices = [];
        }
        if (_tailOrder.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_tailOrder, clearArray: false);
            _tailOrder = [];
        }
        if (_sortKeys.Length > 0)
        {
            ArrayPool<PrimarySortKey>.Shared.Return(_sortKeys, clearArray: false);
            _sortKeys = [];
        }
        if (_heapEntries.Length > 0)
        {
            ArrayPool<TopKHeapEntry>.Shared.Return(_heapEntries, clearArray: false);
            _heapEntries = [];
        }
        if (_survKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_survKeys, clearArray: false);
            _survKeys = [];
        }
        if (_tempoKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_tempoKeys, clearArray: false);
            _tempoKeys = [];
        }
        if (_investKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_investKeys, clearArray: false);
            _investKeys = [];
        }
        if (_optKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_optKeys, clearArray: false);
            _optKeys = [];
        }
        if (_auxKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_auxKeys, clearArray: false);
            _auxKeys = [];
        }
        if (_selDom.Length > 0)
        {
            ArrayPool<ParetoDomKey>.Shared.Return(_selDom, clearArray: false);
            _selDom = [];
        }
        if (_selectedMarks.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_selectedMarks, clearArray: false);
            _selectedMarks = [];
        }
        if (_nodeSigs.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_nodeSigs, clearArray: false);
            _nodeSigs = [];
        }
        if (_nodeFineSigs.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_nodeFineSigs, clearArray: false);
            _nodeFineSigs = [];
        }
        if (_nodeStructHashes.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_nodeStructHashes, clearArray: false);
            _nodeStructHashes = [];
        }
        if (_sigKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_sigKeys, clearArray: false);
            _sigKeys = [];
        }
        if (_sigCounts.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_sigCounts, clearArray: false);
            _sigCounts = [];
        }
        if (_sigFirstStruct.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_sigFirstStruct, clearArray: false);
            _sigFirstStruct = [];
        }
        if (_sigSecondStruct.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_sigSecondStruct, clearArray: false);
            _sigSecondStruct = [];
        }
        if (_fineSigKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_fineSigKeys, clearArray: false);
            _fineSigKeys = [];
        }
        if (_fineSigCounts.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_fineSigCounts, clearArray: false);
            _fineSigCounts = [];
        }
        if (_heapSigKeys.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_heapSigKeys, clearArray: false);
            _heapSigKeys = [];
        }
        if (_heapSigCounts.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_heapSigCounts, clearArray: false);
            _heapSigCounts = [];
        }
        if (_heapSigWorstIdx.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_heapSigWorstIdx, clearArray: false);
            _heapSigWorstIdx = [];
        }
        _capacity = 0;
        _sigCapacity = 0;
    }
}
