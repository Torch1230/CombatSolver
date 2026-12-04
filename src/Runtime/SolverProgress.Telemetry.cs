namespace CombatSolver;

/// <summary>
/// Pure read-only telemetry DTO for live search visualization (zero UI/Godot/PlanAction coupling).
/// </summary>
internal sealed record SearchVisualizerTelemetry(
    double NodesPerSecond,
    long TotalExpandedNodes,
    double ElapsedSeconds,
    SearchPhaseKind PhaseKind,
    int PhaseFocusTurn,
    int ActiveFrontierTurn,
    int BestRouteTurns,
    int BestRouteGeneration,
    bool HasCandidate,
    bool BestWon,
    bool BestSurvives,
    int BestProjectedHpLost,
    int BestPlannedPotions,
    int BestRouteActionCount,
    int[]? BestRouteTurnActionCounts = null,
    int StartTurnNumber = 1,
    bool IsFinal = false);

/// <summary>
/// Pure convergence milestone sample for the battle loss seismograph (Direction C).
/// </summary>
internal readonly record struct SearchConvergencePoint(
    double ElapsedSeconds,
    int ProjectedHpLost,
    int PlannedPotions,
    bool Won,
    bool Survives,
    int RouteTurns,
    int Generation);
