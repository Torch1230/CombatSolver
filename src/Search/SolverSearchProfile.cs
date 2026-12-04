namespace CombatSolver;

internal sealed record SolverSearchProfile(
    int BeamWidth,
    int MaxExpandedNodes,
    int MaxCardBranchesPerNode,
    int MaxPileChoiceBranchesPerAction,
    int MaxHandChoiceBranchesPerAction,
    int SoftTimeBudgetMilliseconds)
{
    public static SolverSearchProfile Default { get; } = new(
        BeamWidth: 96,
        MaxExpandedNodes: 150_000,
        MaxCardBranchesPerNode: 64,
        MaxPileChoiceBranchesPerAction: 18,
        MaxHandChoiceBranchesPerAction: 24,
        SoftTimeBudgetMilliseconds: (int)SearchPolicySnapshot.DefaultMaxCombatSolveSeconds * 1_000);

    internal static SolverSearchProfile Wide(int width, int nodes) => Default with
    {
        BeamWidth = width,
        MaxExpandedNodes = nodes,
        MaxCardBranchesPerNode = width == 480 ? 96 : 128,
        MaxPileChoiceBranchesPerAction = width == 480 ? 24 : 36,
        MaxHandChoiceBranchesPerAction = width == 480 ? 32 : 48,
    };
}
