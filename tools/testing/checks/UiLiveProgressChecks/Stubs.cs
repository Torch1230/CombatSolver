using System.Globalization;
using System.Text.Json;

namespace CombatSolver;

internal enum SearchPhaseKind
{
    None = 0,
    BaselineNoPotion = 1,
    BaselineRoute = 2,
    EvaluatingPotions = 3,
    OptimizingPotions = 4,
    SeekingSurvival = 5,
    DeepeningStrategy = 6,
    ExploringAltOpenings = 7,
    RefiningEndgame = 8,
    WideDeepening = 9,
}

internal static class SolverText
{
    private static IReadOnlyDictionary<string, string> _english = new Dictionary<string, string>(StringComparer.Ordinal);

    internal static bool IsEnglish { get; set; }

    internal static void LoadEnglish(string jsonPath)
    {
        string raw = File.ReadAllText(jsonPath);
        _english = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
            ?? throw new InvalidOperationException("English.json deserialized to null.");
    }

    public static string Get(string source)
    {
        if (!IsEnglish)
            return source;
        if (!_english.TryGetValue(source, out string? translated))
            throw new KeyNotFoundException($"Missing English.json key: '{source}'");
        return translated;
    }

    public static string Format(FormattableString source)
        => string.Format(CultureInfo.InvariantCulture, Get(source.Format), source.GetArguments());
}
