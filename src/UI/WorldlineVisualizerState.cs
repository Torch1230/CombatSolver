namespace CombatSolver;

internal enum VisualizerRunState : byte
{
    Idle = 0,
    Searching = 1,
    Settling = 2,
    Frozen = 3,
}

internal enum VisualizerPulseKind : byte
{
    Normal = 0,
    Potion = 1,
    Survival = 2,
    Opening = 3,
    Endgame = 4,
}

internal enum VisualizerDeltaKind : byte
{
    FirstWin = 0,
    ZeroDamage = 1,
    HpImproved = 2,
    PotionSaved = 3,
    ShorterRoute = 4,
    BetterLine = 5,
}

internal struct WorldlineBranchPulse
{
    public bool Active;
    public VisualizerPulseKind Kind;
    public float Progress;
    public float Speed;
    public float StartColumn;
    public float EndColumn;
    public float Y0;
    public float Y1;
    public float Y2;
    public float Y3;
    public float TailLength;
    public float Intensity;
    public float Width;
    public bool PrunesAtEnd;
}

internal struct WorldlineEmberParticle
{
    public bool Active;
    public float ColumnPos;
    public float YNorm;
    public float VelColumn;
    public float VelY;
    public float Age;
    public float Lifetime;
    public float Size;
    public bool IsGold;
}

internal struct WorldlineRippleWave
{
    public bool Active;
    public float ColumnPos;
    public float YNorm;
    public float Age;
    public float Duration;
    public float MaxRadius;
    public bool IsFirstWin;
}

internal struct WorldlineFloatingDelta
{
    public bool Active;
    public VisualizerDeltaKind Kind;
    public int Value;
    public float ColumnPos;
    public float YNorm;
    public float Age;
    public float Duration;
}

internal struct WorldlineTrunkNodeSpring
{
    public float CurrentY;
    public float VelocityY;
    public float TargetY;
    public float CurrentActionWeight;
    public float TargetActionWeight;
    public float Glow;
}

/// <summary>
/// Pure .NET animation simulation and convergence history state for the Worldline Loom (Direction A)
/// and Battle Loss Convergence Seismograph (Direction C). Zero Godot/UI dependencies and zero per-frame
/// heap allocations via fixed-capacity struct object pools.
/// </summary>
internal sealed class WorldlineVisualizerState
{
    public const int MaxTurnColumns = 16;
    public const int BranchPulseCapacity = 140;
    public const int EmberParticleCapacity = 84;
    public const int RippleWaveCapacity = 12;
    public const int FloatingDeltaCapacity = 8;
    public const int MaxConvergencePoints = 64;
    public const float FreezeFadeDurationSeconds = 0.6f;
    public const float PlateauQuietThresholdSeconds = 4.0f;

    private readonly WorldlineBranchPulse[] _branchPulses = new WorldlineBranchPulse[BranchPulseCapacity];
    private readonly WorldlineEmberParticle[] _emberParticles = new WorldlineEmberParticle[EmberParticleCapacity];
    private readonly WorldlineRippleWave[] _rippleWaves = new WorldlineRippleWave[RippleWaveCapacity];
    private readonly WorldlineFloatingDelta[] _floatingDeltas = new WorldlineFloatingDelta[FloatingDeltaCapacity];
    private readonly WorldlineTrunkNodeSpring[] _trunkNodes = new WorldlineTrunkNodeSpring[MaxTurnColumns];
    private readonly int[] _turnActionCounts = new int[MaxTurnColumns];
    private readonly SearchConvergencePoint[] _convergencePoints = new SearchConvergencePoint[MaxConvergencePoints];

    private int _branchCursor;
    private int _emberCursor;
    private int _rippleCursor;
    private int _deltaCursor;
    private int _convergenceCount;
    private float _spawnAccumulator;
    private uint _rngState = 0x9E3779B9u;

    public WorldlineVisualizerState()
    {
        ResetTrunkNodes(generationSeed: 0, anchorIndex: -1);
    }

    public VisualizerRunState RunState { get; private set; } = VisualizerRunState.Idle;
    public bool IsActiveForProcess => RunState is VisualizerRunState.Searching or VisualizerRunState.Settling;

    public int StartTurnNumber { get; private set; } = 1;
    public SearchPhaseKind PhaseKind { get; private set; } = SearchPhaseKind.None;
    public int PhaseFocusTurn { get; private set; }
    public int AnchorColumnIndex { get; private set; } = -1;
    public float AnchorRingAngle { get; private set; }

    public int ActiveFrontierTurn { get; private set; } = 1;
    public int BestRouteTurns { get; private set; }
    public int BestRouteGeneration { get; private set; }
    public bool HasCandidate { get; private set; }
    public bool BestWon { get; private set; }
    public bool BestSurvives { get; private set; }
    public int BestProjectedHpLost { get; private set; }
    public int BestPlannedPotions { get; private set; }
    public int BestRouteActionCount { get; private set; }

    public long TotalExpandedNodes { get; private set; }
    public double TargetNodesPerSecond { get; private set; }
    public double DisplayedNodesPerSecond { get; private set; }
    public double ElapsedSeconds { get; private set; }
    public float VisualElapsedSeconds { get; private set; }

    public float VisibleColumns { get; private set; } = 3f;
    public int TargetColumns { get; private set; } = 3;
    public float SimulationTime { get; private set; }
    public float FreezeElapsed { get; private set; }
    public float ActivityLevel { get; private set; }
    public float FirstWinFlash { get; private set; }
    public float TimeSinceLastBreakthrough { get; private set; }

    public int BreakthroughCount { get; private set; }
    public int ActiveBranchPulseCount { get; private set; }
    public int ActiveEmberCount { get; private set; }
    public int ActiveRippleCount { get; private set; }
    public int ActiveFloatingDeltaCount { get; private set; }
    public int ConvergenceCount => _convergenceCount;

    public bool IsPlateauStable
        => BestWon
            && RunState == VisualizerRunState.Searching
            && TimeSinceLastBreakthrough >= PlateauQuietThresholdSeconds;

    public ReadOnlySpan<WorldlineBranchPulse> BranchPulses => _branchPulses;
    public ReadOnlySpan<WorldlineEmberParticle> EmberParticles => _emberParticles;
    public ReadOnlySpan<WorldlineRippleWave> RippleWaves => _rippleWaves;
    public ReadOnlySpan<WorldlineFloatingDelta> FloatingDeltas => _floatingDeltas;
    public ReadOnlySpan<WorldlineTrunkNodeSpring> TrunkNodes => _trunkNodes;
    public ReadOnlySpan<int> TurnActionCounts => _turnActionCounts;
    public ReadOnlySpan<SearchConvergencePoint> ConvergencePoints => _convergencePoints.AsSpan(0, _convergenceCount);

    public void BeginSearch(int startTurnNumber)
    {
        ClearPools();
        _convergenceCount = 0;
        _spawnAccumulator = 0f;
        _rngState = 0x9E3779B9u ^ (uint)(startTurnNumber * 2654435761u);
        if (_rngState == 0u)
            _rngState = 0x9E3779B9u;

        StartTurnNumber = Math.Max(1, startTurnNumber);
        RunState = VisualizerRunState.Searching;
        PhaseKind = SearchPhaseKind.None;
        PhaseFocusTurn = 0;
        AnchorColumnIndex = -1;
        AnchorRingAngle = 0f;

        ActiveFrontierTurn = 1;
        BestRouteTurns = 0;
        BestRouteGeneration = 0;
        HasCandidate = false;
        BestWon = false;
        BestSurvives = false;
        BestProjectedHpLost = 0;
        BestPlannedPotions = 0;
        BestRouteActionCount = 0;

        TotalExpandedNodes = 0;
        TargetNodesPerSecond = 0d;
        DisplayedNodesPerSecond = 0d;
        ElapsedSeconds = 0d;
        VisualElapsedSeconds = 0f;

        TargetColumns = 3;
        VisibleColumns = 3f;
        FreezeElapsed = 0f;
        ActivityLevel = 1f;
        FirstWinFlash = 0f;
        TimeSinceLastBreakthrough = 0f;
        BreakthroughCount = 0;

        Array.Clear(_turnActionCounts);
        ResetTrunkNodes(generationSeed: 0, anchorIndex: -1);
    }

    public void ResetToIdle()
    {
        ClearPools();
        _convergenceCount = 0;
        RunState = VisualizerRunState.Idle;
        ActivityLevel = 0f;
        FreezeElapsed = 0f;
        FirstWinFlash = 0f;
        HasCandidate = false;
        BestWon = false;
        BestSurvives = false;
        BestRouteTurns = 0;
        BestRouteGeneration = 0;
        AnchorColumnIndex = -1;
        DisplayedNodesPerSecond = 0d;
        TargetNodesPerSecond = 0d;
        Array.Clear(_turnActionCounts);
    }

    public void IngestTelemetry(SearchVisualizerTelemetry telemetry)
    {
        if (RunState is VisualizerRunState.Idle or VisualizerRunState.Frozen)
        {
            if (telemetry.IsFinal && HasCandidate && telemetry.BestRouteGeneration <= BestRouteGeneration)
                return;
            BeginSearch(telemetry.StartTurnNumber);
        }

        if (telemetry.StartTurnNumber > 0)
            StartTurnNumber = telemetry.StartTurnNumber;

        PhaseKind = telemetry.PhaseKind;
        PhaseFocusTurn = telemetry.PhaseFocusTurn;
        TotalExpandedNodes = Math.Max(TotalExpandedNodes, telemetry.TotalExpandedNodes);
        ElapsedSeconds = Math.Max(ElapsedSeconds, Math.Max(0d, telemetry.ElapsedSeconds));
        if (VisualElapsedSeconds < (float)ElapsedSeconds)
            VisualElapsedSeconds = (float)ElapsedSeconds;
        TargetNodesPerSecond = Math.Max(0d, telemetry.NodesPerSecond);
        if (DisplayedNodesPerSecond <= 0d && TargetNodesPerSecond > 0d)
            DisplayedNodesPerSecond = TargetNodesPerSecond;

        ActiveFrontierTurn = Math.Clamp(Math.Max(1, telemetry.ActiveFrontierTurn), 1, MaxTurnColumns);

        int routeTurns = Math.Clamp(telemetry.BestRouteTurns, 0, MaxTurnColumns);
        int desiredColumns = telemetry.IsFinal
            ? Math.Clamp(routeTurns > 0 ? routeTurns : ActiveFrontierTurn, 1, MaxTurnColumns)
            : telemetry.BestWon && routeTurns > 0
                ? Math.Clamp(Math.Max(routeTurns, Math.Min(ActiveFrontierTurn, routeTurns + 1)), 2, MaxTurnColumns)
                : Math.Clamp(Math.Max(Math.Max(routeTurns, ActiveFrontierTurn), 2), 2, MaxTurnColumns);
        TargetColumns = desiredColumns;

        if (PhaseKind == SearchPhaseKind.RefiningEndgame && PhaseFocusTurn > 0)
        {
            int rel = PhaseFocusTurn - StartTurnNumber;
            AnchorColumnIndex = Math.Clamp(rel, 0, Math.Max(0, TargetColumns - 1));
        }
        else
        {
            AnchorColumnIndex = -1;
        }

        if (telemetry.BestRouteTurnActionCounts is { } actionCounts)
            CopyTurnActionCounts(actionCounts);

        bool isBreakthrough = telemetry.HasCandidate
            && (!HasCandidate || telemetry.BestRouteGeneration > BestRouteGeneration);

        if (isBreakthrough)
        {
            ApplyBreakthrough(
                generation: Math.Max(BestRouteGeneration + 1, telemetry.BestRouteGeneration),
                won: telemetry.BestWon,
                survives: telemetry.BestSurvives,
                projectedHpLost: Math.Max(0, telemetry.BestProjectedHpLost),
                plannedPotions: Math.Max(0, telemetry.BestPlannedPotions),
                routeTurns: routeTurns > 0 ? routeTurns : Math.Max(1, ActiveFrontierTurn),
                routeActionCount: Math.Max(0, telemetry.BestRouteActionCount),
                elapsedSeconds: ElapsedSeconds);
        }
        else if (telemetry.HasCandidate)
        {
            BestWon = telemetry.BestWon;
            BestSurvives = telemetry.BestSurvives;
            BestProjectedHpLost = Math.Max(0, telemetry.BestProjectedHpLost);
            BestPlannedPotions = Math.Max(0, telemetry.BestPlannedPotions);
            if (routeTurns > 0)
                BestRouteTurns = routeTurns;
            if (telemetry.BestRouteActionCount > 0)
                BestRouteActionCount = telemetry.BestRouteActionCount;
        }

        if (telemetry.IsFinal)
            BeginSettling();
    }

    /// <summary>
    /// Finalizes visualization from a pure UI snapshot summary (handles cached/reused/instant routes
    /// and guarantees clean settling even when live streaming ticks did not arrive).
    /// </summary>
    public void ApplyCompletedSummary(
        int startTurnNumber,
        int routeTurns,
        bool won,
        bool survives,
        int projectedHpLost,
        int plannedPotions,
        ReadOnlySpan<int> turnActionCounts,
        double elapsedSeconds = 0d)
    {
        int clampedTurns = Math.Clamp(Math.Max(1, routeTurns), 1, MaxTurnColumns);
        bool freshCompletion = RunState is VisualizerRunState.Idle or VisualizerRunState.Frozen;
        if (freshCompletion)
        {
            BeginSearch(startTurnNumber);
            ElapsedSeconds = Math.Max(0d, elapsedSeconds);
            VisualElapsedSeconds = (float)ElapsedSeconds;
        }
        else if (elapsedSeconds > ElapsedSeconds)
        {
            ElapsedSeconds = elapsedSeconds;
            VisualElapsedSeconds = Math.Max(VisualElapsedSeconds, (float)ElapsedSeconds);
        }

        StartTurnNumber = Math.Max(1, startTurnNumber);
        ActiveFrontierTurn = clampedTurns;
        TargetColumns = clampedTurns;
        AnchorColumnIndex = -1;
        CopyTurnActionCounts(turnActionCounts);

        int totalActions = 0;
        for (int i = 0; i < turnActionCounts.Length; i++)
            totalActions += Math.Max(0, turnActionCounts[i]);

        bool differs = !HasCandidate
            || won != BestWon
            || survives != BestSurvives
            || Math.Max(0, projectedHpLost) != BestProjectedHpLost
            || Math.Max(0, plannedPotions) != BestPlannedPotions
            || clampedTurns != BestRouteTurns;

        if (differs)
        {
            ApplyBreakthrough(
                generation: BestRouteGeneration + 1,
                won: won,
                survives: survives,
                projectedHpLost: Math.Max(0, projectedHpLost),
                plannedPotions: Math.Max(0, plannedPotions),
                routeTurns: clampedTurns,
                routeActionCount: totalActions,
                elapsedSeconds: ElapsedSeconds);
        }

        BeginSettling();
        if (freshCompletion)
        {
            // Cached / instant solve: snap columns immediately and do a brief gentle settle.
            VisibleColumns = TargetColumns;
            FreezeElapsed = FreezeFadeDurationSeconds * 0.45f;
        }
    }

    public void FreezeSearch()
    {
        if (RunState == VisualizerRunState.Searching)
            BeginSettling();
    }

    public bool Advance(float deltaSeconds)
    {
        if (RunState is VisualizerRunState.Idle or VisualizerRunState.Frozen)
            return false;

        float dt = Math.Clamp(deltaSeconds, 0f, 0.05f);
        if (dt <= 0f)
            return true;

        SimulationTime += dt;

        // Smooth column scaling & spacing interpolation.
        float colLerp = 1f - MathF.Exp(-dt * 5.8f);
        VisibleColumns += (TargetColumns - VisibleColumns) * colLerp;
        if (MathF.Abs(VisibleColumns - TargetColumns) < 0.005f)
            VisibleColumns = TargetColumns;

        if (AnchorColumnIndex >= 0)
            AnchorRingAngle = (AnchorRingAngle + dt * 1.45f) % MathF.Tau;

        FirstWinFlash = MathF.Max(0f, FirstWinFlash - dt * 1.55f);

        if (RunState == VisualizerRunState.Searching)
        {
            ActivityLevel = 1f;
            if (HasCandidate)
                TimeSinceLastBreakthrough += dt;

            float maxVisualElapsed = (float)ElapsedSeconds + 0.85f;
            VisualElapsedSeconds = MathF.Min(maxVisualElapsed, VisualElapsedSeconds + dt);

            double speedBlend = 1d - Math.Exp(-dt / 0.20d);
            DisplayedNodesPerSecond += (TargetNodesPerSecond - DisplayedNodesPerSecond) * speedBlend;
            if (Math.Abs(TargetNodesPerSecond - DisplayedNodesPerSecond) < 1d)
                DisplayedNodesPerSecond = TargetNodesPerSecond;

            SpawnPulsesForThroughput(dt);
        }
        else if (RunState == VisualizerRunState.Settling)
        {
            FreezeElapsed += dt;
            float t = Math.Clamp(FreezeElapsed / FreezeFadeDurationSeconds, 0f, 1f);
            float smooth = t * t * (3f - 2f * t);
            ActivityLevel = 1f - smooth;

            if (FreezeElapsed >= FreezeFadeDurationSeconds)
            {
                FinishSettlingToFrozen();
                return true;
            }
        }

        UpdateTrunkSprings(dt);
        UpdateBranchPulses(dt);
        UpdateEmbers(dt);
        UpdateRipples(dt);
        UpdateFloatingDeltas(dt);
        return true;
    }

    public static void EvaluateCubicBezier(
        in WorldlineBranchPulse pulse,
        float t,
        out float colPos,
        out float yNorm)
    {
        float u = 1f - t;
        float u2 = u * u;
        float t2 = t * t;
        colPos = pulse.StartColumn + (pulse.EndColumn - pulse.StartColumn) * t;
        yNorm = (u2 * u * pulse.Y0)
            + (3f * u2 * t * pulse.Y1)
            + (3f * u * t2 * pulse.Y2)
            + (t2 * t * pulse.Y3);
    }

    private void BeginSettling()
    {
        if (RunState == VisualizerRunState.Settling)
            return;
        RunState = VisualizerRunState.Settling;
        FreezeElapsed = 0f;
        AnchorColumnIndex = -1;
        if (BestRouteTurns > 0)
            TargetColumns = Math.Clamp(BestRouteTurns, 1, MaxTurnColumns);
    }

    private void FinishSettlingToFrozen()
    {
        FreezeElapsed = FreezeFadeDurationSeconds;
        ActivityLevel = 0f;
        FirstWinFlash = 0f;
        VisibleColumns = TargetColumns;
        ClearPools();
        for (int i = 0; i < MaxTurnColumns; i++)
        {
            _trunkNodes[i].CurrentY = _trunkNodes[i].TargetY;
            _trunkNodes[i].VelocityY = 0f;
            _trunkNodes[i].CurrentActionWeight = _trunkNodes[i].TargetActionWeight;
            _trunkNodes[i].Glow = 0f;
        }
        RunState = VisualizerRunState.Frozen;
    }

    private void ClearPools()
    {
        Array.Clear(_branchPulses);
        Array.Clear(_emberParticles);
        Array.Clear(_rippleWaves);
        Array.Clear(_floatingDeltas);
        ActiveBranchPulseCount = 0;
        ActiveEmberCount = 0;
        ActiveRippleCount = 0;
        ActiveFloatingDeltaCount = 0;
        _branchCursor = 0;
        _emberCursor = 0;
        _rippleCursor = 0;
        _deltaCursor = 0;
    }

    private void CopyTurnActionCounts(ReadOnlySpan<int> counts)
    {
        int len = Math.Min(MaxTurnColumns, counts.Length);
        for (int i = 0; i < MaxTurnColumns; i++)
        {
            int c = i < len ? Math.Max(0, counts[i]) : 0;
            _turnActionCounts[i] = c;
            _trunkNodes[i].TargetActionWeight = c > 0
                ? Math.Clamp(0.20f + c * 0.11f, 0.20f, 1.0f)
                : 0.25f;
        }
    }

    private void ApplyBreakthrough(
        int generation,
        bool won,
        bool survives,
        int projectedHpLost,
        int plannedPotions,
        int routeTurns,
        int routeActionCount,
        double elapsedSeconds)
    {
        bool prevHas = HasCandidate;
        bool prevWon = BestWon;
        int prevHp = BestProjectedHpLost;
        int prevPotions = BestPlannedPotions;
        int prevTurns = BestRouteTurns;

        HasCandidate = true;
        BestRouteGeneration = generation;
        BestWon = won;
        BestSurvives = survives;
        BestProjectedHpLost = projectedHpLost;
        BestPlannedPotions = plannedPotions;
        BestRouteTurns = Math.Clamp(routeTurns, 1, MaxTurnColumns);
        BestRouteActionCount = routeActionCount;
        TimeSinceLastBreakthrough = 0f;
        BreakthroughCount++;

        RecordConvergencePoint(new SearchConvergencePoint(
            ElapsedSeconds: elapsedSeconds,
            ProjectedHpLost: projectedHpLost,
            PlannedPotions: plannedPotions,
            Won: won,
            Survives: survives,
            RouteTurns: BestRouteTurns,
            Generation: generation));

        // Re-weave golden trunk rail targets (keeping RefiningEndgame prefix locked!).
        ReweaveTrunkTargets(generation, AnchorColumnIndex);

        int focusCol = AnchorColumnIndex >= 0
            ? Math.Clamp(AnchorColumnIndex, 0, Math.Max(0, TargetColumns - 1))
            : Math.Clamp(BestRouteTurns - 1, 0, Math.Max(0, TargetColumns - 1));
        float focusY = _trunkNodes[focusCol].TargetY;

        bool isFirstWin = won && !prevWon;
        if (isFirstWin)
        {
            FirstWinFlash = 1.0f;
            for (int i = 0; i < MaxTurnColumns; i++)
                _trunkNodes[i].Glow = 1.0f;
        }
        else
        {
            int glowStart = AnchorColumnIndex >= 0 ? AnchorColumnIndex : 0;
            for (int i = glowStart; i < MaxTurnColumns; i++)
                _trunkNodes[i].Glow = MathF.Max(_trunkNodes[i].Glow, 0.85f);
        }

        SpawnRipple(focusCol, focusY, isFirstWin);
        SpawnBreakthroughEmbers(focusCol, focusY, isFirstWin ? 10 : 5, isGold: won);

        if (won)
        {
            if (isFirstWin)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.FirstWin, 0, focusCol, focusY);
            }
            else if (projectedHpLost == 0 && prevHp > 0)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.ZeroDamage, 0, focusCol, focusY);
            }
            else if (prevHas && prevWon && plannedPotions < prevPotions)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.PotionSaved, prevPotions - plannedPotions, focusCol, focusY);
            }
            else if (prevHas && prevWon && projectedHpLost < prevHp)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.HpImproved, prevHp - projectedHpLost, focusCol, focusY);
            }
            else if (prevHas && prevWon && BestRouteTurns < prevTurns)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.ShorterRoute, prevTurns - BestRouteTurns, focusCol, focusY);
            }
            else if (prevHas)
            {
                SpawnFloatingDelta(VisualizerDeltaKind.BetterLine, 0, focusCol, focusY);
            }
        }
    }

    private void RecordConvergencePoint(SearchConvergencePoint point)
    {
        if (_convergenceCount > 0)
        {
            ref readonly SearchConvergencePoint last = ref _convergencePoints[_convergenceCount - 1];
            if (last.Generation == point.Generation
                && last.ProjectedHpLost == point.ProjectedHpLost
                && last.PlannedPotions == point.PlannedPotions
                && last.Won == point.Won)
            {
                _convergencePoints[_convergenceCount - 1] = point;
                return;
            }
        }

        if (_convergenceCount < MaxConvergencePoints)
        {
            _convergencePoints[_convergenceCount++] = point;
            return;
        }

        // Preserve first anchor point [0] and recent tail [1..MaxConvergencePoints-1].
        // Prefer evicting the oldest non-first interior point with the smallest HP delta.
        int evictIdx = 1;
        int smallestDelta = int.MaxValue;
        int searchLimit = MaxConvergencePoints - 2;
        for (int i = 1; i < searchLimit; i++)
        {
            if (_convergencePoints[i].Won && !_convergencePoints[i - 1].Won)
                continue; // Preserve first-win milestone!
            int delta = Math.Abs(_convergencePoints[i].ProjectedHpLost - _convergencePoints[i - 1].ProjectedHpLost)
                + Math.Abs(_convergencePoints[i].PlannedPotions - _convergencePoints[i - 1].PlannedPotions) * 10;
            if (delta < smallestDelta)
            {
                smallestDelta = delta;
                evictIdx = i;
                if (delta == 0)
                    break;
            }
        }
        for (int i = evictIdx; i < MaxConvergencePoints - 1; i++)
            _convergencePoints[i] = _convergencePoints[i + 1];
        _convergencePoints[MaxConvergencePoints - 1] = point;
    }

    private void ResetTrunkNodes(int generationSeed, int anchorIndex)
    {
        for (int i = 0; i < MaxTurnColumns; i++)
        {
            float y = ComputeRailTargetY(generationSeed, i);
            _trunkNodes[i] = new WorldlineTrunkNodeSpring
            {
                CurrentY = y,
                VelocityY = 0f,
                TargetY = y,
                CurrentActionWeight = 0.30f,
                TargetActionWeight = 0.30f,
                Glow = 0f,
            };
        }
        if (anchorIndex >= 0 && anchorIndex < MaxTurnColumns)
            _trunkNodes[anchorIndex].Glow = 0.6f;
    }

    private void ReweaveTrunkTargets(int generation, int anchorIndex)
    {
        int startCol = anchorIndex >= 0 ? anchorIndex : 0;
        for (int i = startCol; i < MaxTurnColumns; i++)
        {
            float nextY = ComputeRailTargetY(generation, i);
            float delta = nextY - _trunkNodes[i].CurrentY;
            _trunkNodes[i].TargetY = nextY;
            _trunkNodes[i].VelocityY += Math.Clamp(delta * 2.2f, -1.6f, 1.6f);
        }
    }

    private static float ComputeRailTargetY(int generation, int col)
    {
        if (generation == 0)
            return 0.50f + MathF.Sin(col * 0.9f) * 0.06f;

        uint h = (uint)((generation * 73856093) ^ ((col + 1) * 19349663) ^ 0x517CC1B7);
        h ^= h >> 13;
        h *= 0x5BD1E995u;
        h ^= h >> 15;
        float u = (h & 0xFFFFu) / 65535f; // 0..1
        // Keep trunk in an elegant central loom band (0.24..0.76) with smooth breathing amplitude.
        float spread = col == 0 ? 0.16f : 0.25f;
        return 0.50f + (u - 0.5f) * 2f * spread;
    }

    private void SpawnPulsesForThroughput(float dt)
    {
        double effectiveRate = Math.Max(DisplayedNodesPerSecond, TargetNodesPerSecond);
        float speedNorm = effectiveRate > 0d
            ? Math.Clamp(MathF.Log10(1f + (float)effectiveRate) / 5.4f, 0.18f, 1.0f)
            : 0.24f;
        float pulsesPerSecond = 11f + 45f * speedNorm;
        _spawnAccumulator += pulsesPerSecond * dt;

        int spawnBudget = Math.Min(6, (int)_spawnAccumulator);
        if (spawnBudget <= 0)
            return;
        _spawnAccumulator -= spawnBudget;

        int maxCol = Math.Max(1, TargetColumns - 1);
        int frontierCol = Math.Clamp(ActiveFrontierTurn - 1, 1, maxCol);
        float speedScale = 0.80f + 1.15f * speedNorm;

        for (int s = 0; s < spawnBudget; s++)
        {
            VisualizerPulseKind kind = PickPulseKind();
            float startCol;
            float endCol;
            float y0;
            float spread;

            if (kind == VisualizerPulseKind.Endgame && AnchorColumnIndex >= 0)
            {
                int anchor = Math.Clamp(AnchorColumnIndex, 0, Math.Max(0, maxCol - 1));
                startCol = anchor + (NextFloat() < 0.72f ? 0f : NextFloat() * Math.Max(0.5f, maxCol - anchor - 0.5f));
                endCol = MathF.Min(maxCol, startCol + 0.65f + NextFloat() * Math.Max(0.6f, maxCol - startCol + 0.2f));
                y0 = SampleTrunkY(startCol);
                spread = 0.34f;
            }
            else if (kind == VisualizerPulseKind.Opening)
            {
                startCol = NextFloat() < 0.75f ? 0f : NextFloat() * 0.4f;
                endCol = MathF.Min(maxCol, startCol + 0.8f + NextFloat() * Math.Min(2.4f, maxCol));
                y0 = SampleTrunkY(startCol);
                spread = 0.42f;
            }
            else if (kind == VisualizerPulseKind.Survival)
            {
                startCol = NextFloat() * Math.Max(0.5f, frontierCol - 0.2f);
                endCol = MathF.Min(maxCol, MathF.Max(startCol + 0.6f, frontierCol + NextFloat() * 0.5f));
                y0 = SampleTrunkY(startCol);
                spread = 0.30f;
            }
            else
            {
                float launchSpan = MathF.Max(0.4f, MathF.Min(maxCol - 0.4f, frontierCol));
                startCol = NextFloat() * launchSpan;
                float hop = 0.65f + NextFloat() * MathF.Max(0.75f, maxCol - startCol);
                endCol = MathF.Min(maxCol, startCol + hop);
                y0 = SampleTrunkY(startCol);
                spread = kind == VisualizerPulseKind.Potion ? 0.36f : 0.32f;
            }

            if (endCol <= startCol + 0.15f)
                endCol = MathF.Min(maxCol, startCol + 0.5f);

            float dir = NextFloat() < 0.5f ? -1f : 1f;
            float offset1 = dir * (0.06f + NextFloat() * spread * 0.55f);
            float offset2 = dir * (0.10f + NextFloat() * spread);
            float offset3 = offset2 + (NextFloat() - 0.5f) * 0.14f;

            bool prunes = NextFloat() < 0.56f;
            float y1 = Math.Clamp(y0 + offset1, 0.08f, 0.92f);
            float y2 = Math.Clamp(y0 + offset2, 0.06f, 0.94f);
            float y3 = prunes
                ? Math.Clamp(y0 + offset3, 0.05f, 0.95f)
                : Math.Clamp(SampleTrunkY(endCol) + (NextFloat() - 0.5f) * 0.16f, 0.08f, 0.92f);

            ref WorldlineBranchPulse slot = ref AcquireBranchPulseSlot();
            slot = new WorldlineBranchPulse
            {
                Active = true,
                Kind = kind,
                Progress = 0f,
                Speed = (0.72f + NextFloat() * 0.85f) * speedScale,
                StartColumn = startCol,
                EndColumn = endCol,
                Y0 = y0,
                Y1 = y1,
                Y2 = y2,
                Y3 = y3,
                TailLength = 0.18f + NextFloat() * 0.16f,
                Intensity = kind == VisualizerPulseKind.Normal
                    ? 0.42f + NextFloat() * 0.28f
                    : 0.62f + NextFloat() * 0.32f,
                Width = kind is VisualizerPulseKind.Potion or VisualizerPulseKind.Endgame
                    ? 1.35f + NextFloat() * 0.55f
                    : 1.05f + NextFloat() * 0.50f,
                PrunesAtEnd = prunes,
            };
        }
    }

    private VisualizerPulseKind PickPulseKind()
    {
        float r = NextFloat();
        if (PhaseKind == SearchPhaseKind.RefiningEndgame && AnchorColumnIndex >= 0)
            return r < 0.80f ? VisualizerPulseKind.Endgame : VisualizerPulseKind.Normal;
        if (PhaseKind is SearchPhaseKind.EvaluatingPotions or SearchPhaseKind.OptimizingPotions)
            return r < 0.48f ? VisualizerPulseKind.Potion : VisualizerPulseKind.Normal;
        if (PhaseKind == SearchPhaseKind.ExploringAltOpenings)
            return r < 0.72f ? VisualizerPulseKind.Opening : VisualizerPulseKind.Normal;
        if (PhaseKind == SearchPhaseKind.SeekingSurvival || !BestWon)
            return r < 0.56f ? VisualizerPulseKind.Survival : VisualizerPulseKind.Normal;
        return r < 0.12f && BestPlannedPotions > 0
            ? VisualizerPulseKind.Potion
            : VisualizerPulseKind.Normal;
    }

    private float SampleTrunkY(float colPos)
    {
        int lo = Math.Clamp((int)MathF.Floor(colPos), 0, MaxTurnColumns - 1);
        int hi = Math.Clamp(lo + 1, 0, MaxTurnColumns - 1);
        float frac = Math.Clamp(colPos - lo, 0f, 1f);
        return _trunkNodes[lo].CurrentY + (_trunkNodes[hi].CurrentY - _trunkNodes[lo].CurrentY) * frac;
    }

    private void UpdateTrunkSprings(float dt)
    {
        const float stiffness = 115f;
        const float damping = 16.5f;
        float weightLerp = 1f - MathF.Exp(-dt * 6.5f);

        for (int i = 0; i < MaxTurnColumns; i++)
        {
            ref WorldlineTrunkNodeSpring node = ref _trunkNodes[i];
            float force = (node.TargetY - node.CurrentY) * stiffness;
            node.VelocityY = (node.VelocityY + force * dt) * MathF.Exp(-damping * dt);
            node.CurrentY = Math.Clamp(node.CurrentY + node.VelocityY * dt, 0.14f, 0.86f);
            node.CurrentActionWeight += (node.TargetActionWeight - node.CurrentActionWeight) * weightLerp;
            if (node.Glow > 0f)
                node.Glow = MathF.Max(0f, node.Glow - dt * 1.45f);
        }
    }

    private void UpdateBranchPulses(float dt)
    {
        float speedMul = RunState == VisualizerRunState.Settling ? 1.65f : 1.0f;
        int active = 0;
        for (int i = 0; i < BranchPulseCapacity; i++)
        {
            ref WorldlineBranchPulse p = ref _branchPulses[i];
            if (!p.Active)
                continue;
            p.Progress += p.Speed * speedMul * dt;
            if (p.Progress >= 1f + p.TailLength)
            {
                if (p.PrunesAtEnd && RunState == VisualizerRunState.Searching)
                    SpawnPrunedEmber(p.EndColumn, p.Y3, isGold: false);
                p.Active = false;
                continue;
            }
            active++;
        }
        ActiveBranchPulseCount = active;
    }

    private void UpdateEmbers(float dt)
    {
        float drag = MathF.Exp(-dt * 2.4f);
        int active = 0;
        for (int i = 0; i < EmberParticleCapacity; i++)
        {
            ref WorldlineEmberParticle e = ref _emberParticles[i];
            if (!e.Active)
                continue;
            e.Age += dt;
            if (e.Age >= e.Lifetime)
            {
                e.Active = false;
                continue;
            }
            e.ColumnPos += e.VelColumn * dt;
            e.YNorm += e.VelY * dt;
            e.VelColumn *= drag;
            e.VelY *= drag;
            active++;
        }
        ActiveEmberCount = active;
    }

    private void UpdateRipples(float dt)
    {
        int active = 0;
        for (int i = 0; i < RippleWaveCapacity; i++)
        {
            ref WorldlineRippleWave r = ref _rippleWaves[i];
            if (!r.Active)
                continue;
            r.Age += dt;
            if (r.Age >= r.Duration)
            {
                r.Active = false;
                continue;
            }
            active++;
        }
        ActiveRippleCount = active;
    }

    private void UpdateFloatingDeltas(float dt)
    {
        int active = 0;
        for (int i = 0; i < FloatingDeltaCapacity; i++)
        {
            ref WorldlineFloatingDelta d = ref _floatingDeltas[i];
            if (!d.Active)
                continue;
            d.Age += dt;
            if (d.Age >= d.Duration)
            {
                d.Active = false;
                continue;
            }
            active++;
        }
        ActiveFloatingDeltaCount = active;
    }

    private void SpawnPrunedEmber(float colPos, float yNorm, bool isGold)
    {
        ref WorldlineEmberParticle slot = ref AcquireEmberSlot();
        float dirY = yNorm < 0.5f ? -1f : 1f;
        slot = new WorldlineEmberParticle
        {
            Active = true,
            ColumnPos = colPos,
            YNorm = yNorm,
            VelColumn = 0.08f + NextFloat() * 0.24f,
            VelY = (dirY * (0.04f + NextFloat() * 0.14f)) + (NextFloat() - 0.5f) * 0.08f,
            Age = 0f,
            Lifetime = isGold ? 0.55f + NextFloat() * 0.35f : 0.45f + NextFloat() * 0.40f,
            Size = isGold ? 1.7f + NextFloat() * 1.1f : 1.2f + NextFloat() * 1.0f,
            IsGold = isGold,
        };
    }

    private void SpawnBreakthroughEmbers(float colPos, float yNorm, int count, bool isGold)
    {
        for (int i = 0; i < count; i++)
        {
            ref WorldlineEmberParticle slot = ref AcquireEmberSlot();
            float angle = (i / (float)Math.Max(1, count)) * MathF.Tau + NextFloat() * 0.4f;
            float spd = 0.12f + NextFloat() * 0.22f;
            slot = new WorldlineEmberParticle
            {
                Active = true,
                ColumnPos = colPos,
                YNorm = yNorm,
                VelColumn = MathF.Cos(angle) * spd * 1.4f,
                VelY = MathF.Sin(angle) * spd * 0.7f,
                Age = 0f,
                Lifetime = 0.55f + NextFloat() * 0.35f,
                Size = 1.6f + NextFloat() * 1.1f,
                IsGold = isGold,
            };
        }
    }

    private void SpawnRipple(float colPos, float yNorm, bool isFirstWin)
    {
        ref WorldlineRippleWave slot = ref AcquireRippleSlot();
        slot = new WorldlineRippleWave
        {
            Active = true,
            ColumnPos = colPos,
            YNorm = yNorm,
            Age = 0f,
            Duration = isFirstWin ? 0.92f : 0.68f,
            MaxRadius = isFirstWin ? 42f : 28f,
            IsFirstWin = isFirstWin,
        };
    }

    private void SpawnFloatingDelta(VisualizerDeltaKind kind, int value, float colPos, float yNorm)
    {
        ref WorldlineFloatingDelta slot = ref AcquireFloatingDeltaSlot();
        slot = new WorldlineFloatingDelta
        {
            Active = true,
            Kind = kind,
            Value = value,
            ColumnPos = colPos,
            YNorm = yNorm,
            Age = 0f,
            Duration = kind == VisualizerDeltaKind.FirstWin ? 1.85f : 1.45f,
        };
    }

    private ref WorldlineBranchPulse AcquireBranchPulseSlot()
    {
        for (int i = 0; i < BranchPulseCapacity; i++)
        {
            int idx = (_branchCursor + i) % BranchPulseCapacity;
            if (!_branchPulses[idx].Active)
            {
                _branchCursor = (idx + 1) % BranchPulseCapacity;
                return ref _branchPulses[idx];
            }
        }
        int overwrite = _branchCursor;
        _branchCursor = (_branchCursor + 1) % BranchPulseCapacity;
        return ref _branchPulses[overwrite];
    }

    private ref WorldlineEmberParticle AcquireEmberSlot()
    {
        for (int i = 0; i < EmberParticleCapacity; i++)
        {
            int idx = (_emberCursor + i) % EmberParticleCapacity;
            if (!_emberParticles[idx].Active)
            {
                _emberCursor = (idx + 1) % EmberParticleCapacity;
                return ref _emberParticles[idx];
            }
        }
        int overwrite = _emberCursor;
        _emberCursor = (_emberCursor + 1) % EmberParticleCapacity;
        return ref _emberParticles[overwrite];
    }

    private ref WorldlineRippleWave AcquireRippleSlot()
    {
        for (int i = 0; i < RippleWaveCapacity; i++)
        {
            int idx = (_rippleCursor + i) % RippleWaveCapacity;
            if (!_rippleWaves[idx].Active)
            {
                _rippleCursor = (idx + 1) % RippleWaveCapacity;
                return ref _rippleWaves[idx];
            }
        }
        int overwrite = _rippleCursor;
        _rippleCursor = (_rippleCursor + 1) % RippleWaveCapacity;
        return ref _rippleWaves[overwrite];
    }

    private ref WorldlineFloatingDelta AcquireFloatingDeltaSlot()
    {
        for (int i = 0; i < FloatingDeltaCapacity; i++)
        {
            int idx = (_deltaCursor + i) % FloatingDeltaCapacity;
            if (!_floatingDeltas[idx].Active)
            {
                _deltaCursor = (idx + 1) % FloatingDeltaCapacity;
                return ref _floatingDeltas[idx];
            }
        }
        int overwrite = _deltaCursor;
        _deltaCursor = (_deltaCursor + 1) % FloatingDeltaCapacity;
        return ref _floatingDeltas[overwrite];
    }

    private float NextFloat()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }
}
