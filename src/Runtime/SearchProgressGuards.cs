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
        bool isPreliminary)
        => !showcaseMode
            && completedCSharpSearch
            && !playerInputObserved
            && isSearchCompletion
            && !isPreliminary;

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
