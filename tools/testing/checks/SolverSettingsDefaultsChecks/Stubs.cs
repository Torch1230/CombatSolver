// Minimal Godot/runtime boundary stubs so the production SolverSettings, SearchPolicySnapshot,
// and SolverSearchProfile files can be compiled and tested without the game binaries.
namespace Godot
{
    public readonly record struct Vector2(float X, float Y);

    public static class ProjectSettings
    {
        public static Func<string, string>? GlobalizePathOverride { get; set; }
        public static string GlobalizePath(string uri) => GlobalizePathOverride?.Invoke(uri) ?? uri;
    }
}

namespace CombatSolver.HotSearch
{
    internal static class HotSearchConstants
    {
        public const int MaximumSearchMaxDegreeOfParallelism = 16;
    }
}

namespace CombatSolver
{
    internal static class Entry
    {
        public static bool IsLiveAutoPilotMode { get; set; }
        public static StubLogger Logger { get; } = new();
    }

    internal sealed class StubLogger
    {
        public void Info(string message) { }
    }

    internal enum SolverTheftPolicy
    {
        None,
        PreserveResources,
    }

    internal enum GrowthSource
    {
        HandOfGreed,
        TheHunt,
        Feed,
    }

    internal readonly struct GrowthExtras
    {
        public IReadOnlyList<KeyValuePair<string, int>> Entries => Array.Empty<KeyValuePair<string, int>>();
    }

    internal readonly record struct GrowthValues(int HandOfGreed = 0, int TheHunt = 0, int Feed = 0)
    {
        public bool IsEnabled => HandOfGreed > 0 || TheHunt > 0 || Feed > 0;
        public GrowthExtras Extras => default;

        public int Get(GrowthSource source) => source switch
        {
            GrowthSource.HandOfGreed => HandOfGreed,
            GrowthSource.TheHunt => TheHunt,
            GrowthSource.Feed => Feed,
            _ => 0,
        };

        public void ValidateBudgets() { }
    }

    internal sealed class GrowthOpportunityTargets
    {
        public static GrowthOpportunityTargets Empty { get; } = new();
        public bool HasTargets => false;
        public bool IsBounded => true;
        public bool IsSatisfiedBy(GrowthValues _) => true;
    }

    internal sealed class SearchDiagnosticsSink
    {
        public static SearchDiagnosticsSink Null { get; } = new();
    }

    internal sealed class SearchInteractionState
    {
    }
}
