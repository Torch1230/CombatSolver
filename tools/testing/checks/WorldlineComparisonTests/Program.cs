using System.Text.Json;
using CombatSolver;

static void Check(bool pass, string name)
{
    if (!pass)
        throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

static WorldlineValue Route(int damage, int potionCost = 0, int uses = 0)
    => new(true, 0, 0, false, -100 * damage, potionCost, damage, uses, 2)
    {
        PlayerHp = 80 - damage,
        PlayerMaxHp = 80,
    };

static WorldlineVerdict Compare(WorldlineValue anchor, WorldlineValue candidate)
    => WorldlineComparison.Compare(anchor, candidate, preserveResources: false);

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

Check(!WorldlineComparison.IsCompleteSearch(true, false, false, true, 0)
    && WorldlineComparison.IsCompleteSearch(true, false, true, true, 0),
    "player HP target stops early while a normally completed High result qualifies");
Check(!WorldlineComparison.IsCompleteSearch(false, false, true, true, 0)
    && !WorldlineComparison.IsCompleteSearch(true, true, true, true, 0)
    && !WorldlineComparison.IsCompleteSearch(true, false, true, true, 1),
    "adoption or cache, user stop and action truncation exclude evidence");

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
Check(Compare(Route(9) with { Won = false }, Route(5)) == WorldlineVerdict.RescueVictory,
    "RescueVictory has a diagnostic verdict");
Check(WorldlineComparison.IsVictoryWitness(true, true, true)
    && !WorldlineComparison.IsVictoryWitness(true, false, true)
    && !WorldlineComparison.IsVictoryWitness(false, true, true),
    "native victory and kernel victory must both confirm the same outcome");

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
