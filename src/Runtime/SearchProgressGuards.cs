namespace CombatSolver;

/// <summary>
/// Pure lifecycle guards for live search progress, route adoption, cache persistence, and BetterWorldline tracking.
/// </summary>
internal static class SearchProgressGuards
{
    public static bool ShouldStoreInRouteCache(
        bool isSearchCompletion,
        bool stopRequested,
        bool isPreliminary)
        => isSearchCompletion && !stopRequested && !isPreliminary;

    public static bool ShouldObserveForBetterWorldline(
        bool showcaseMode,
        bool completedCSharpSearch,
        bool playerInputObserved,
        bool isSearchCompletion,
        bool isPreliminary,
        bool isRouteAdoptionWithExactVictory = false)
        => TryObserveForBetterWorldline(
            showcaseMode,
            completedCSharpSearch,
            playerInputObserved,
            isSearchCompletion,
            isPreliminary,
            isRouteAdoptionWithExactVictory,
            out _);

    public static bool TryObserveForBetterWorldline(
        bool showcaseMode,
        bool completedCSharpSearch,
        bool playerInputObserved,
        bool isSearchCompletion,
        bool isPreliminary,
        bool isRouteAdoptionWithExactVictory,
        out string? skipReason)
    {
        if (showcaseMode)
        {
            skipReason = "showcase_mode";
            return false;
        }
        if (!completedCSharpSearch)
        {
            skipReason = "not_csharp_search";
            return false;
        }
        if (playerInputObserved)
        {
            skipReason = "player_input_observed";
            return false;
        }
        if (isPreliminary)
        {
            skipReason = "preliminary_result";
            return false;
        }
        if (!isSearchCompletion && !isRouteAdoptionWithExactVictory)
        {
            skipReason = "unsupported_scope_or_unwon_adoption";
            return false;
        }
        skipReason = null;
        return true;
    }

    public static bool CanAdoptCurrentRoute(
        bool hasActiveSearch,
        bool hasTakeoverRequest,
        bool canAcceptTakeover,
        bool hasRenderedAdoptionSeed,
        bool hasCurrentStoppedRoute,
        bool canTurnSetupAdopt)
        => (hasActiveSearch && !hasTakeoverRequest && canAcceptTakeover && hasRenderedAdoptionSeed)
            || hasCurrentStoppedRoute
            || canTurnSetupAdopt;
}
