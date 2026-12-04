using System.Text.Json;
using CombatSolver;

static void Check(bool pass, string name)
{
    if (!pass)
        throw new InvalidOperationException($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
}

static string ResolveRepositoryRoot()
{
    DirectoryInfo? dir = new(AppContext.BaseDirectory);
    while (dir != null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "CombatSolver.csproj")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new InvalidOperationException("Unable to locate repository root containing CombatSolver.csproj.");
}

static WorldlineValue Route(int damage, int potionCost = 0, int uses = 0)
    => new(true, 0, 0, false, -100 * damage, potionCost, damage, uses, 2)
    {
        PlayerHp = Math.Max(0, 80 - damage),
        PlayerMaxHp = 80,
    };

static WorldlineVerdict Compare(WorldlineValue anchor, WorldlineValue candidate)
    => WorldlineComparison.Compare(anchor, candidate, preserveResources: false);

string repoRoot = ResolveRepositoryRoot();
SolverText.LoadEnglish(Path.Combine(repoRoot, "src", "UI", "English.json"));

// =========================================================================
// 1. Anchor retention, tightening, and qualification gates (P0-1)
// =========================================================================
WorldlineValue anchor = Route(0);
Check(Compare(anchor, Route(25)) == WorldlineVerdict.Worsened
    && Compare(anchor, Route(18)) == WorldlineVerdict.Worsened
    && !WorldlineComparison.CanTighten(true, true, false, Compare(anchor, Route(25))),
    "0 -> 25 -> 18 keeps the opening anchor");
Check(WorldlineComparison.CanTighten(true, true, false, Compare(Route(10), Route(8)))
    && !WorldlineComparison.CanTighten(true, true, true, WorldlineVerdict.Improved)
    && !WorldlineComparison.CanTighten(false, true, false, WorldlineVerdict.Improved)
    && !WorldlineComparison.CanTighten(true, false, false, WorldlineVerdict.Improved),
    "strict improvement tightens only the original root and policy before divergence");

// Exact centi-precision winning routes qualify regardless of widening TimeLimit/NodeLimit,
// unrelated ActionLimitTruncations, PlayerTarget early stop, cache restore, or winning RouteAdoption.
Check(WorldlineComparison.TryQualifySearch(
        isSearchCompletion: true, isRouteAdoption: false, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: true,
        defeatTerminalEligible: false, defeatSearchCompleted: false, out string? winReason)
    && winReason == null,
    "exact winning SearchCompletion qualifies even after TimeLimit/NodeLimit/PlayerTarget/ActionLimitTruncations");

Check(WorldlineComparison.TryQualifySearch(
        isSearchCompletion: false, isRouteAdoption: true, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: true,
        defeatTerminalEligible: false, defeatSearchCompleted: false, out string? adoptedWinReason)
    && adoptedWinReason == null,
    "exact winning RouteAdoption qualifies for BetterWorldline anchoring and comparison");

Check(!WorldlineComparison.TryQualifySearch(
        isSearchCompletion: false, isRouteAdoption: true, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: false,
        defeatTerminalEligible: true, defeatSearchCompleted: true, out string? adoptedUnwonReason)
    && adoptedUnwonReason == "unwon_route_adoption",
    "unwon RouteAdoption is rejected");

Check(!WorldlineComparison.TryQualifySearch(
        isSearchCompletion: true, isRouteAdoption: false, isPreliminary: true, stopped: false,
        hasExactCentiTerminal: true, terminalWon: true,
        defeatTerminalEligible: false, defeatSearchCompleted: true, out string? prelimReason)
    && prelimReason == "preliminary_result",
    "preliminary search preview is rejected even when winning");

Check(!WorldlineComparison.TryQualifySearch(
        isSearchCompletion: true, isRouteAdoption: false, isPreliminary: false, stopped: true,
        hasExactCentiTerminal: true, terminalWon: true,
        defeatTerminalEligible: false, defeatSearchCompleted: true, out string? stoppedReason)
    && stoppedReason == "stopped_by_user",
    "user-stopped search is rejected");

Check(!WorldlineComparison.TryQualifySearch(
        isSearchCompletion: false, isRouteAdoption: false, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: true,
        defeatTerminalEligible: false, defeatSearchCompleted: true, out string? scopeReason)
    && scopeReason == "unsupported_result_scope",
    "CurrentTurnAdoption is rejected");

Check(WorldlineComparison.TryQualifySearch(
        isSearchCompletion: true, isRouteAdoption: false, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: false,
        defeatTerminalEligible: true, defeatSearchCompleted: true, out string? defeatReason)
    && defeatReason == null,
    "completed defeat search qualifies as RescueVictory anchor");

Check(!WorldlineComparison.TryQualifySearch(
        isSearchCompletion: true, isRouteAdoption: false, isPreliminary: false, stopped: false,
        hasExactCentiTerminal: true, terminalWon: false,
        defeatTerminalEligible: true, defeatSearchCompleted: false, out string? incompleteDefeatReason)
    && incompleteDefeatReason == "incomplete_defeat_search",
    "incomplete defeat search is rejected");

// SearchProgressGuards: RouteAdoption with exact victory is observed for BetterWorldline
// while STILL strictly forbidden from writing to routeCache.
Check(SearchProgressGuards.ShouldObserveForBetterWorldline(
        showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
        isSearchCompletion: false, isPreliminary: false, isRouteAdoptionWithExactVictory: true)
    && !SearchProgressGuards.ShouldStoreInRouteCache(
        isSearchCompletion: false, stopRequested: false, isPreliminary: false)
    && !SearchProgressGuards.ShouldObserveForBetterWorldline(
        showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
        isSearchCompletion: false, isPreliminary: false, isRouteAdoptionWithExactVictory: false)
    && !SearchProgressGuards.ShouldObserveForBetterWorldline(
        showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
        isSearchCompletion: false, isPreliminary: true, isRouteAdoptionWithExactVictory: true)
    && !SearchProgressGuards.ShouldObserveForBetterWorldline(
        showcaseMode: false, completedCSharpSearch: false, playerInputObserved: false,
        isSearchCompletion: true, isPreliminary: false, isRouteAdoptionWithExactVictory: false),
    "RouteAdoption with exact victory observes BetterWorldline without polluting routeCache");

// =========================================================================
// 2. Economic comparison, Turn 2 ReSearch (48 -> 18), and RescueVictory (P0-2)
// =========================================================================
WorldlineValue turn1TimeoutWin = Route(48);
WorldlineValue turn2ManualBetter = Route(18);
WorldlineVerdict turn2Verdict = Compare(turn1TimeoutWin, turn2ManualBetter);
Check(turn2Verdict == WorldlineVerdict.Improved
    && WorldlineComparison.ShouldConfirmCandidate(
        turn2Verdict, WorldlineWitnessKind.ReSearch, previousCandidate: null, turn2ManualBetter, preserveResources: false),
    "Turn 1 timeout-win anchor (48 HP) -> Turn 2 manual ReSearch (18 HP) triggers BetterWorldline");

Check(Compare(Route(10, 900, 1), Route(5, 1800, 1)) == WorldlineVerdict.Worsened
    && Compare(Route(10), Route(5, 0, 1) with { Turn = 3 }) == WorldlineVerdict.Improved,
    "same-slot expensive swap loses while a generated potion stays free across turns");
Check(!WorldlineComparison.SatisfiesPotionConstraints(true, 1, 0, 0, 0, 0, 0)
    && WorldlineComparison.SatisfiesPotionConstraints(true, 1, 1, 1, 1, 1, 0)
    && !WorldlineComparison.SatisfiesPotionConstraints(false, 1, 0, 1, 0, 1, 0)
    && !WorldlineComparison.SatisfiesPotionConstraints(false, 1, 0, 0, 1, 0, 1)
    && !WorldlineComparison.SatisfiesPotionConstraints(false, 0, 0, 1, 0, 0, 0),
    "Disabled, Force, original-bottle identity and explicit RequireAtLeastOne");

foreach (string deathSave in new[] { "Fairy", "Lizard Tail" })
{
    WorldlineValue rescued = Route(0) with { DeathSaveUseCount = 1, NetPersistentHpDeltaCenti = 4000 };
    Check(Compare(Route(9), rescued) == WorldlineVerdict.Worsened
        && Compare(rescued, Route(9)) == WorldlineVerdict.Improved, $"{deathSave} preservation outranks HP");
}
Check(WorldlineComparison.Compare(Route(15) with { OutstandingStolen = 1 }, Route(20), true)
    == WorldlineVerdict.Improved, "PreserveResources ranks recovered theft first");
Check(Compare(Route(8), Route(8) with { GrowthHpCredit = 4, NetPersistentHpDeltaCenti = -400 })
    == WorldlineVerdict.Improved
    && Compare(Route(8), Route(8) with { RelicHealingHpCredit = 3, NetPersistentHpDeltaCenti = -500 })
    == WorldlineVerdict.Improved, "Feed and threshold relic healing enter exact persistent value");
Check(Compare(Route(2) with { NetPersistentHpDeltaCenti = -70 },
    Route(1) with { NetPersistentHpDeltaCenti = -35 }) == WorldlineVerdict.Improved,
    "0.35x ActEndingBoss centi-HP win");
Check(Compare(Route(9), Route(0, 900, 1)) == WorldlineVerdict.Equivalent,
    "equal-cost 9-for-9 trade stays silent");

// RescueVictory now confirms (both ReSearch and CombatVictory) and supports further tightening!
WorldlineValue defeatAnchor = Route(80) with { Won = false, PlayerHp = 0 };
WorldlineValue rescueTurn2 = Route(22);
WorldlineValue rescueBetter = Route(10);
WorldlineVerdict rescueVerdict = Compare(defeatAnchor, rescueTurn2);
Check(rescueVerdict == WorldlineVerdict.RescueVictory
    && WorldlineComparison.ShouldConfirmCandidate(
        rescueVerdict, WorldlineWitnessKind.ReSearch, previousCandidate: null, rescueTurn2, preserveResources: false)
    && WorldlineComparison.ShouldConfirmCandidate(
        rescueVerdict, WorldlineWitnessKind.ReSearch, previousCandidate: rescueTurn2, rescueBetter, preserveResources: false)
    && !WorldlineComparison.ShouldConfirmCandidate(
        rescueVerdict, WorldlineWitnessKind.ReSearch, previousCandidate: rescueBetter, rescueTurn2, preserveResources: false)
    && WorldlineComparison.ShouldConfirmCandidate(
        rescueVerdict, WorldlineWitnessKind.CombatVictory, previousCandidate: rescueTurn2, rescueTurn2, preserveResources: false),
    "RescueVictory confirms on ReSearch and CombatVictory and upgrades on better lines");

Check(WorldlineComparison.IsVictoryWitness(true, true, true)
    && !WorldlineComparison.IsVictoryWitness(true, false, true)
    && !WorldlineComparison.IsVictoryWitness(false, true, true),
    "native victory and kernel victory must both confirm the same outcome");

// =========================================================================
// 3. Quantitative & RescueVictory bilingual banner copy (P0-2 + P0-3)
// =========================================================================
WorldlineWitness hpSaveResearch = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.ReSearch, 1, 2, Route(48), Route(18));
WorldlineWitness hpSaveVictory = hpSaveResearch with { Kind = WorldlineWitnessKind.CombatVictory };
WorldlineWitness hpAndPotionSave = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.ReSearch, 1, 2, Route(48, 900, 1), Route(18, 0, 0));
WorldlineWitness hpSaveExtraPotion = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.CombatVictory, 1, 2, Route(48, 0, 0), Route(12, 900, 1));
WorldlineWitness potionOnlySave = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.ReSearch, 1, 2, Route(10, 900, 1), Route(10, 0, 0));
WorldlineWitness potionTradeSave = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.CombatVictory, 1, 2, Route(5, 1800, 2), Route(8, 900, 1));
WorldlineWitness deathSaveWin = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.CombatVictory, 1, 2,
    Route(5) with { DeathSaveUseCount = 1 }, Route(9));
WorldlineWitness netGainWin = new("s1", "s1:1", "s1:2", 3, WorldlineWitnessKind.ReSearch, 1, 2,
    Route(8), Route(8) with { GrowthHpCredit = 4, NetPersistentHpDeltaCenti = -400 });
WorldlineWitness rescueResearchZeroPot = new("s2", "s2:1", "s2:2", 4, WorldlineWitnessKind.ReSearch, 1, 2, defeatAnchor, Route(18, 0, 0));
WorldlineWitness rescueVictoryWithPot = new("s2", "s2:1", "s2:3", 4, WorldlineWitnessKind.CombatVictory, 1, 3, defeatAnchor, Route(14, 900, 1));

SolverText.IsEnglish = false;
Check(WorldlineBannerText.Describe(hpSaveResearch) == "你打出了更优世界线：预计掉血 48 → 18（少掉 30 HP）"
    && WorldlineBannerText.Describe(hpSaveVictory) == "你打出了更优世界线：掉血 48 → 18（少掉 30 HP）"
    && WorldlineBannerText.Describe(hpAndPotionSave) == "你打出了更优世界线：预计掉血 48 → 18（少掉 30 HP，省 1 药）"
    && WorldlineBannerText.Describe(hpSaveExtraPotion) == "你打出了更优世界线：掉血 48 → 12（少掉 36 HP，多用 1 药）"
    && WorldlineBannerText.Describe(potionOnlySave) == "你打出了更优世界线：预计用药 1 → 0（省 1 药，掉血同为 10 HP）"
    && WorldlineBannerText.Describe(potionTradeSave) == "你打出了更优世界线：用药 2 → 1（省 1 药，掉血 5 → 8 HP）"
    && WorldlineBannerText.Describe(deathSaveWin) == "你打出了更优世界线：省下保命触发（掉血 5 → 9 HP）"
    && WorldlineBannerText.Describe(netGainWin) == "你打出了更优世界线：预计综合收益 +4 等价 HP（掉血 8 → 8 HP）"
    && WorldlineBannerText.Describe(rescueResearchZeroPot) == "你逆转了求解器判负的对局！预计掉血 18 HP · 0 药，欢迎一键提交！"
    && WorldlineBannerText.Describe(rescueVictoryWithPot) == "你逆转了求解器判负的对局！实际掉血 14 HP · 用 1 药，欢迎一键提交！",
    "ZH quantitative and RescueVictory worldline banner copy matches exact templates");

SolverText.IsEnglish = true;
Check(WorldlineBannerText.Describe(hpSaveResearch) == "Better worldline: projected HP loss 48 → 18 (saves 30 HP)"
    && WorldlineBannerText.Describe(hpSaveVictory) == "Better worldline: HP loss 48 → 18 (saved 30 HP)"
    && WorldlineBannerText.Describe(hpAndPotionSave) == "Better worldline: projected HP loss 48 → 18 (saves 30 HP, 1 fewer potion(s))"
    && WorldlineBannerText.Describe(hpSaveExtraPotion) == "Better worldline: HP loss 48 → 12 (saved 36 HP, +1 potion(s))"
    && WorldlineBannerText.Describe(potionOnlySave) == "Better worldline: projected potions 1 → 0 (saves 1, same 10 HP loss)"
    && WorldlineBannerText.Describe(potionTradeSave) == "Better worldline: potions 2 → 1 (saved 1, HP loss 5 → 8)"
    && WorldlineBannerText.Describe(deathSaveWin) == "Better worldline: saved a death-save trigger (HP loss 5 → 9)"
    && WorldlineBannerText.Describe(netGainWin) == "Better worldline: projected +4 net equiv. HP (HP loss 8 → 8)"
    && WorldlineBannerText.Describe(rescueResearchZeroPot) == "You turned around a fight the solver called a loss! Projected loss: 18 HP · 0 potions — quick submit!"
    && WorldlineBannerText.Describe(rescueVictoryWithPot) == "You won a fight the solver called a loss! Actual loss: 14 HP · 1 potion(s) — quick submit!",
    "EN quantitative and RescueVictory worldline banner copy matches exact templates");
SolverText.IsEnglish = false;

// =========================================================================
// 4. Banner coexistence & post-combat floating bar lifecycle (P0-3)
// =========================================================================
{
    WorldlineBannerState bannerState = new();

    // Anomaly banner + BetterWorldline banner MUST coexist in combat (no mutual exclusion).
    WorldlineBannerView inCombatBoth = bannerState.Evaluate(
        inCombat: true,
        hasAnomalyPrompt: true,
        currentWorldline: hpSaveResearch,
        selectedWorldline: hpSaveResearch);
    Check(inCombatBoth.ShowAnomalyBanner
        && inCombatBoth.ShowInCombatWorldlineBanner
        && !inCombatBoth.ShowPostCombatWorldlineBar
        && ReferenceEquals(inCombatBoth.ActiveWorldline, hpSaveResearch),
        "anomaly banner and golden BetterWorldline banner coexist in combat");

    // Uploading an anomaly BEFORE any BetterWorldline exists does NOT mark a later worldline submitted.
    bannerState.MarkSubmitted(selectedWorldline: null);

    // CombatVictory confirmed right before Reset("combat_ended"): CurrentWorldline becomes null,
    // SelectedWorldline stays preserved, and post-combat floating bar remains visible!
    Check(bannerState.TryEnterPostCombat(hpSaveVictory, combatWon: true),
        "CombatVictory preserves post-combat floating golden bar after combat_ended");
    WorldlineBannerView postCombatVisible = bannerState.Evaluate(
        inCombat: false,
        hasAnomalyPrompt: false,
        currentWorldline: null,
        selectedWorldline: hpSaveVictory);
    Check(!postCombatVisible.ShowAnomalyBanner
        && !postCombatVisible.ShowInCombatWorldlineBanner
        && postCombatVisible.ShowPostCombatWorldlineBar
        && ReferenceEquals(postCombatVisible.ActiveWorldline, hpSaveVictory),
        "post-combat floating golden bar stays visible reading SelectedWorldline");

    // Dismissing hides the post-combat bar and prevents re-showing the same witness.
    bannerState.DismissPostCombat();
    WorldlineBannerView afterDismiss = bannerState.Evaluate(
        inCombat: false, hasAnomalyPrompt: false, currentWorldline: null, selectedWorldline: hpSaveVictory);
    Check(!afterDismiss.ShowPostCombatWorldlineBar
        && !bannerState.TryEnterPostCombat(hpSaveVictory, combatWon: true),
        "dismissing post-combat golden bar hides it until next combat");

    // Next combat clears post-combat state and dismiss history.
    bannerState.OnCombatStarting();
    WorldlineWitness nextFightVictory = rescueVictoryWithPot;
    Check(bannerState.TryEnterPostCombat(nextFightVictory, combatWon: true),
        "next combat RescueVictory enters post-combat golden bar cleanly");

    // Submitting marks the session submitted so subsequent Reset("combat_ended") does not re-nag.
    bannerState.MarkSubmitted(nextFightVictory);
    Check(bannerState.IsSubmitted(nextFightVictory)
        && !bannerState.TryEnterPostCombat(nextFightVictory, combatWon: true),
        "submitted worldline does not re-open post-combat floating bar");

    // Entering another combat automatically clears any active post-combat bar.
    WorldlineBannerState nextCombatClearState = new();
    Check(nextCombatClearState.TryEnterPostCombat(hpSaveVictory, combatWon: true),
        "active post-combat bar is armed before next combat");
    nextCombatClearState.OnCombatStarting();
    Check(!nextCombatClearState.Evaluate(false, false, null, hpSaveVictory).ShowPostCombatWorldlineBar,
        "starting next combat automatically clears post-combat golden bar");

    // Losing a fight after an earlier ReSearch witness does NOT show the post-combat victory bar.
    WorldlineBannerState defeatEndState = new();
    Check(!defeatEndState.TryEnterPostCombat(hpSaveResearch, combatWon: false),
        "defeat combat end does not show post-combat victory bar for an earlier ReSearch witness");
}

// =========================================================================
// 5. Legacy HP loss arithmetic & v2 report payload schema
// =========================================================================
foreach (var (before, after) in new[] { (Route(9), Route(0, 1800, 1)), (Route(0, 900, 1), Route(5)) })
{
    WorldlineLegacyHpLoss legacy = WorldlineComparison.LegacyHpLoss(before, after);
    Check(legacy.Reduction == legacy.Before - legacy.After
        && legacy.AdditionalPotionCount == Math.Max(0, after.ProjectedBattlePotionCount - before.ProjectedBattlePotionCount)
        && legacy.PotionHpCost == 9 * legacy.AdditionalPotionCount
        && legacy.PotionAdjustedHpReduction == legacy.Reduction - legacy.PotionHpCost,
        "legacy HP loss uses the server's arithmetic for both positive and negative reduction");
}

WorldlineWitness research = new("fight", "fight:1", "fight:2", 3, WorldlineWitnessKind.ReSearch,
    1, 2, Route(10, 400, 1) with { ForfeitsGold = true, PostCombatRelicHeal = 2 }, Route(3, 500, 2));
JsonElement wire = JsonSerializer.SerializeToElement(WorldlineComparison.ToReportPayload(research));
JsonElement deltas = wire.GetProperty("deltas");
JsonElement wireAnchor = wire.GetProperty("anchor");
Check(wire.GetProperty("comparisonVersion").GetInt32() == 2
    && wire.GetProperty("trigger").GetString() == "ManualResearch"
    && wire.GetProperty("verdict").GetString() == "Improved"
    && wire.GetProperty("anchorCheckpointId").GetString() == "fight:1"
    && wire.GetProperty("currentCheckpointId").GetString() == "fight:2"
    && wire.GetProperty("anchorTurnNumber").GetInt32() == 1
    && wire.GetProperty("currentTurnNumber").GetInt32() == 2
    && wire.GetProperty("anchorEngine").GetString() == "csharp"
    && wire.GetProperty("currentEngine").GetString() == "csharp"
    && wire.GetProperty("prefixParityVerified").GetBoolean()
    && wire.GetProperty("hasResourceTradeoff").GetBoolean()
    && !wire.GetProperty("pureParetoDominance").GetBoolean(),
    "ManualResearch records the server's v2 keys and tradeoff classification");
Check(wireAnchor.GetProperty("netEconomicValueCenti").GetInt64() == -1400
    && wire.GetProperty("candidate").GetProperty("netEconomicValueCenti").GetInt64() == -800
    && wireAnchor.GetProperty("forfeitsEncounterGold").GetBoolean()
    && wireAnchor.GetProperty("combatEndedTurn").GetInt32() == 2
    && wireAnchor.GetProperty("endPlayerHp").GetInt32() == 70
    && wireAnchor.GetProperty("endPlayerMaxHp").GetInt32() == 80
    && wireAnchor.GetProperty("postCombatMonotoneHeal").GetInt32() == 2
    && wireAnchor.GetProperty("survives").GetBoolean()
    && deltas.GetProperty("netEconomicValueCenti").GetInt64() == 600
    && deltas.GetProperty("netPersistentHpCenti").GetInt64() == 700
    && deltas.GetProperty("netPotionOpportunityCostCenti").GetInt64() == 100
    && deltas.GetProperty("rawHpLossReduction").GetInt32() == 7,
    "route economics and component deltas use server field names and signs");

WorldlineWitness actual = research with
{
    Kind = WorldlineWitnessKind.CombatVictory,
    Anchor = Route(10),
    Candidate = Route(3),
};
wire = JsonSerializer.SerializeToElement(WorldlineComparison.ToReportPayload(actual));
Check(wire.GetProperty("trigger").GetString() == "ActualVictory"
    && wire.GetProperty("currentEngine").ValueKind == JsonValueKind.Null
    && wire.GetProperty("candidate").GetProperty("won").GetBoolean()
    && wire.GetProperty("pureParetoDominance").GetBoolean()
    && !wire.GetProperty("hasResourceTradeoff").GetBoolean(),
    "ActualVictory records a winning candidate and the pure dominance signal");

JsonElement rescueWire = JsonSerializer.SerializeToElement(WorldlineComparison.ToReportPayload(rescueVictoryWithPot));
Check(rescueWire.GetProperty("trigger").GetString() == "ActualVictory"
    && rescueWire.GetProperty("verdict").GetString() == "Improved"
    && !rescueWire.GetProperty("anchor").GetProperty("won").GetBoolean()
    && rescueWire.GetProperty("candidate").GetProperty("won").GetBoolean(),
    "RescueVictory serializes cleanly with anchor.won=false and candidate.won=true");

foreach (int damage in new[] { 5, 9 })
{
    WorldlineValue before = Route(5) with { DeathSaveUseCount = 1 };
    WorldlineValue after = Route(damage);
    wire = JsonSerializer.SerializeToElement(WorldlineComparison.ToReportPayload(actual with { Anchor = before, Candidate = after }));
    Check(Compare(before, after) == WorldlineVerdict.Improved
        && wire.GetProperty("verdict").GetString() == "ResourceTrade"
        && wire.GetProperty("hasResourceTradeoff").GetBoolean()
        && !wire.GetProperty("pureParetoDominance").GetBoolean()
        && wire.GetProperty("deltas").GetProperty("netEconomicValueCenti").GetInt64() == (5 - damage) * 100,
        $"preservation win keeps its signed delta and uses ResourceTrade on the wire (damage={damage})");
}

Console.WriteLine("WORLDLINE_COMPARISON_TESTS_OK");
