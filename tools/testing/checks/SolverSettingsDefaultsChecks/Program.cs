using System.Text.Json;
using System.Text.RegularExpressions;
using CombatSolver;

const int ExpectedDefaultSeconds = 300;
const int ExpectedDefaultMilliseconds = ExpectedDefaultSeconds * 1_000;

int passed = 0;

void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
    passed++;
}

void CheckThrows<TException>(Action action, string message) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        passed++;
        return;
    }
    throw new InvalidOperationException(message);
}

// 1. Single source of truth across SearchPolicySnapshot, SolverSearchProfile, and SolverSettings.
Check(SearchPolicySnapshot.DefaultMaxCombatSolveSeconds == ExpectedDefaultSeconds,
    $"SearchPolicySnapshot.DefaultMaxCombatSolveSeconds expected {ExpectedDefaultSeconds}, got {SearchPolicySnapshot.DefaultMaxCombatSolveSeconds}.");
Check(SearchPolicySnapshot.MinMaxCombatSolveSeconds == 1.0d,
    $"SearchPolicySnapshot.MinMaxCombatSolveSeconds expected 1, got {SearchPolicySnapshot.MinMaxCombatSolveSeconds}.");
Check(SearchPolicySnapshot.MaxMaxCombatSolveSeconds == 600.0d,
    $"SearchPolicySnapshot.MaxMaxCombatSolveSeconds expected 600, got {SearchPolicySnapshot.MaxMaxCombatSolveSeconds}.");
Check(SolverSettings.DefaultMaxCombatSolveSeconds == ExpectedDefaultSeconds,
    $"SolverSettings.DefaultMaxCombatSolveSeconds expected {ExpectedDefaultSeconds}, got {SolverSettings.DefaultMaxCombatSolveSeconds}.");
Check(SolverSettings.MinimumMaxCombatSolveSeconds == 1,
    $"SolverSettings.MinimumMaxCombatSolveSeconds expected 1, got {SolverSettings.MinimumMaxCombatSolveSeconds}.");
Check(SolverSettings.MaximumMaxCombatSolveSeconds == 600
    && SolverSettings.MaximumMaxCombatSolveSeconds >= ExpectedDefaultSeconds,
    $"SolverSettings.MaximumMaxCombatSolveSeconds expected 600 (>= {ExpectedDefaultSeconds}), got {SolverSettings.MaximumMaxCombatSolveSeconds}.");
Check(SolverSearchProfile.Default.SoftTimeBudgetMilliseconds == ExpectedDefaultMilliseconds,
    $"SolverSearchProfile.Default.SoftTimeBudgetMilliseconds expected {ExpectedDefaultMilliseconds}, got {SolverSearchProfile.Default.SoftTimeBudgetMilliseconds}.");

// 2. Fresh defaults resolve to 300s everywhere (data, live defaults, snapshot, profile, SearchPolicySnapshot)
//    and Rust combat kernel entry is unconditionally disabled.
Check(SolverSettings.CurrentPerformanceMigrationVersion == 251,
    $"CurrentPerformanceMigrationVersion expected 251, got {SolverSettings.CurrentPerformanceMigrationVersion}.");
Check(!SolverSettings.IsRustCombatKernelEnabled,
    "SolverSettings.IsRustCombatKernelEnabled must be false.");

SolverSettingsData fresh = new();
Check(fresh.MaxCombatSolveSeconds == ExpectedDefaultSeconds && !fresh.UseRustCombatKernel,
    $"new SolverSettingsData() unexpected: solve={fresh.MaxCombatSolveSeconds}, rust={fresh.UseRustCombatKernel}.");
SolverSettingsData directAssignedRust = new() { UseRustCombatKernel = true, MaxCombatSolveSeconds = 42 };
Check(!directAssignedRust.UseRustCombatKernel && directAssignedRust.MaxCombatSolveSeconds == 42,
    $"Direct assignment must keep UseRustCombatKernel=false and preserve MaxCombatSolveSeconds=42, got rust={directAssignedRust.UseRustCombatKernel}, solve={directAssignedRust.MaxCombatSolveSeconds}.");
SolverSettingsData withAssignedRust = fresh with { UseRustCombatKernel = true, MaxCombatSolveSeconds = 77 };
Check(!withAssignedRust.UseRustCombatKernel && withAssignedRust.MaxCombatSolveSeconds == 77,
    $"Record with-expression must keep UseRustCombatKernel=false and preserve MaxCombatSolveSeconds=77, got rust={withAssignedRust.UseRustCombatKernel}, solve={withAssignedRust.MaxCombatSolveSeconds}.");

SolverSettingsData liveDefaults = SolverSettings.CreateLiveDefaults();
Check(liveDefaults.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && liveDefaults.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && !liveDefaults.UseRustCombatKernel,
    $"CreateLiveDefaults unexpected: solve={liveDefaults.MaxCombatSolveSeconds}, ver={liveDefaults.PerformanceMigrationVersion}, rust={liveDefaults.UseRustCombatKernel}.");

SolverSettings.ApplyForTesting(liveDefaults with { UseRustCombatKernel = true });
SolverSettingsSnapshot capturedDefaults = SolverSettings.Capture();
Check(capturedDefaults.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && capturedDefaults.Profile.SoftTimeBudgetMilliseconds == ExpectedDefaultMilliseconds
    && !SolverSettings.Current.UseRustCombatKernel
    && !capturedDefaults.UseRustCombatKernel,
    $"Captured default settings unexpected: solve={capturedDefaults.MaxCombatSolveSeconds}, budgetMs={capturedDefaults.Profile.SoftTimeBudgetMilliseconds}, rust={capturedDefaults.UseRustCombatKernel}.");
SolverSettingsSnapshot snapshotDirectRust = capturedDefaults with { UseRustCombatKernel = true };
Check(!snapshotDirectRust.UseRustCombatKernel,
    "SolverSettingsSnapshot.UseRustCombatKernel must remain false even when assigned true.");

SearchPolicySnapshot defaultPolicy = new(
    Profile: SolverSearchProfile.Default,
    PotionPolicy: SolverPotionPolicy.Smart,
    PotionStrategy: new PotionStrategySnapshot(SolverPotionPolicy.Smart, []),
    DetailedDiagnostics: false,
    VerifyIncrementalSearch: false,
    FixedBudget: false,
    MeasurePhasePerformance: false,
    MaxDegreeOfParallelism: 1,
    BudgetOverrideMilliseconds: null,
    IncludeTurnSetup: false,
    TheftPolicy: null,
    ActTransitionBossHpStrategy: BossHpStrategy.ProgressionFirst,
    FinalBossHpStrategy: BossHpStrategy.ProgressionFirst,
    AcceptableBattleHpLoss: 0,
    Diagnostics: SearchDiagnosticsSink.Null);
Check(defaultPolicy.MaxCombatSolveSeconds == ExpectedDefaultSeconds,
    $"new SearchPolicySnapshot(...).MaxCombatSolveSeconds expected {ExpectedDefaultSeconds}, got {defaultPolicy.MaxCombatSolveSeconds}.");

// 3. Legacy configuration migration matrix (upgrades untouched old defaults without overwriting player custom values).
const string legacyV246Json =
    """
    {
      "performanceMigrationVersion": 246,
      "performancePreset": "VeryHigh",
      "searchTimeLimitSeconds": 300,
      "searchBeamWidth": 135,
      "searchMaxExpandedNodes": 500000,
      "acceptableBattleHpLoss": 11
    }
    """;
SolverSettingsData migratedV246 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    SolverSettings.DeserializeForTesting(legacyV246Json));
Check(migratedV246.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV246.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && migratedV246.PerformancePreset == null
    && migratedV246.SearchTimeLimitSeconds == null
    && !migratedV246.UseRustCombatKernel
    && migratedV246.AcceptableBattleHpLoss == 11,
    $"v246 migration failed: solve={migratedV246.MaxCombatSolveSeconds}, ver={migratedV246.PerformanceMigrationVersion}.");

SolverSettingsData migratedV247Default = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 247, MaxCombatSolveSeconds = 4, UseRustCombatKernel = true });
Check(migratedV247Default.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && !migratedV247Default.UseRustCombatKernel,
    $"v247 default 4s should migrate to {ExpectedDefaultSeconds}s, got {migratedV247Default.MaxCombatSolveSeconds}s.");

SolverSettingsData migratedV247Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 247, MaxCombatSolveSeconds = 9, UseRustCombatKernel = true });
Check(migratedV247Custom.MaxCombatSolveSeconds == 9
    && !migratedV247Custom.UseRustCombatKernel,
    $"v247 custom 9s should be preserved, got {migratedV247Custom.MaxCombatSolveSeconds}s.");

SolverSettingsData migratedV248Default = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 248, MaxCombatSolveSeconds = 30, UseRustCombatKernel = true });
Check(migratedV248Default.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV248Default.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && !migratedV248Default.UseRustCombatKernel,
    $"v248 default 30s should migrate to {ExpectedDefaultSeconds}s and disable Rust, got solve={migratedV248Default.MaxCombatSolveSeconds}, rust={migratedV248Default.UseRustCombatKernel}.");

SolverSettingsData migratedV248Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 248, MaxCombatSolveSeconds = 17, UseRustCombatKernel = true });
Check(migratedV248Custom.MaxCombatSolveSeconds == 17
    && !migratedV248Custom.UseRustCombatKernel,
    $"v248 custom 17s should be preserved and disable Rust, got solve={migratedV248Custom.MaxCombatSolveSeconds}, rust={migratedV248Custom.UseRustCombatKernel}.");

SolverSettingsData migratedV249Default = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 249, MaxCombatSolveSeconds = 30, UseRustCombatKernel = true });
Check(migratedV249Default.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV249Default.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && !migratedV249Default.UseRustCombatKernel,
    $"v249 default 30s should migrate to {ExpectedDefaultSeconds}s and force-disable Rust, got solve={migratedV249Default.MaxCombatSolveSeconds}, rust={migratedV249Default.UseRustCombatKernel}.");

SolverSettingsData migratedV249Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 249, MaxCombatSolveSeconds = 60, UseRustCombatKernel = true });
Check(migratedV249Custom.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV249Custom.MaxCombatSolveSeconds == 60
    && !migratedV249Custom.UseRustCombatKernel,
    $"v249 custom 60s should be preserved while force-disabling Rust, got solve={migratedV249Custom.MaxCombatSolveSeconds}, rust={migratedV249Custom.UseRustCombatKernel}.");

SolverSettingsData migratedV250Explicit30 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 250, MaxCombatSolveSeconds = 30, UseRustCombatKernel = true });
Check(migratedV250Explicit30.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV250Explicit30.MaxCombatSolveSeconds == 30
    && !migratedV250Explicit30.UseRustCombatKernel,
    $"v250 explicit 30s should be preserved while force-disabling Rust, got solve={migratedV250Explicit30.MaxCombatSolveSeconds}, rust={migratedV250Explicit30.UseRustCombatKernel}.");

SolverSettingsData migratedV250Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 250, MaxCombatSolveSeconds = 120, UseRustCombatKernel = true });
Check(migratedV250Custom.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && migratedV250Custom.MaxCombatSolveSeconds == 120
    && !migratedV250Custom.UseRustCombatKernel,
    $"v250 custom 120s should be preserved while force-disabling Rust, got solve={migratedV250Custom.MaxCombatSolveSeconds}, rust={migratedV250Custom.UseRustCombatKernel}.");

SolverSettingsData explicitCurrent30 = liveDefaults with { MaxCombatSolveSeconds = 30, UseRustCombatKernel = true };
SolverSettingsData reMigratedExplicit30 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(explicitCurrent30);
Check(reMigratedExplicit30 == explicitCurrent30
    && reMigratedExplicit30.MaxCombatSolveSeconds == 30
    && !explicitCurrent30.UseRustCombatKernel
    && !reMigratedExplicit30.UseRustCombatKernel,
    "Current migration version must preserve an explicit player choice of 30s while keeping UseRustCombatKernel=false.");

// 3b. JSON deserialization & Load() normalization matrix across v248/v249/v250/v251 with "useRustCombatKernel": true.
(int Version, int InputSeconds, int ExpectedSeconds)[] rustJsonCases =
[
    (248, 30, ExpectedDefaultSeconds),
    (248, 17, 17),
    (249, 30, ExpectedDefaultSeconds),
    (249, 60, 60),
    (250, 30, 30),
    (250, 75, 75),
    (251, 30, 30),
    (251, 45, 45),
];
foreach (var testCase in rustJsonCases)
{
    string json =
        $$"""
        {
          "performanceMigrationVersion": {{testCase.Version}},
          "useRustCombatKernel": true,
          "maxCombatSolveSeconds": {{testCase.InputSeconds}}
        }
        """;
    SolverSettingsData deserialized = SolverSettings.DeserializeForTesting(json);
    SolverSettingsData migrated = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(deserialized);
    SolverSettings.ApplyForTesting(migrated);
    SolverSettingsSnapshot captured = SolverSettings.Capture();
    SolverSettingsData roundTripped = SolverSettings.RoundTripForTesting(migrated);
    Check(!deserialized.UseRustCombatKernel
        && !migrated.UseRustCombatKernel
        && !SolverSettings.Current.UseRustCombatKernel
        && !captured.UseRustCombatKernel
        && !roundTripped.UseRustCombatKernel
        && migrated.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
        && migrated.MaxCombatSolveSeconds == testCase.ExpectedSeconds
        && captured.MaxCombatSolveSeconds == testCase.ExpectedSeconds
        && roundTripped.MaxCombatSolveSeconds == testCase.ExpectedSeconds,
        $"JSON rust-disabled matrix failed for v{testCase.Version}/{testCase.InputSeconds}s: " +
        $"deserRust={deserialized.UseRustCombatKernel}, migRust={migrated.UseRustCombatKernel}, " +
        $"solve={migrated.MaxCombatSolveSeconds} (expected {testCase.ExpectedSeconds}), ver={migrated.PerformanceMigrationVersion}.");
}

string tempSettingsDir = Path.Combine(Path.GetTempPath(), "combatsolver-settings-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempSettingsDir);
Func<string, string>? previousGlobalize = Godot.ProjectSettings.GlobalizePathOverride;
try
{
    string tempSettingsPath = Path.Combine(tempSettingsDir, "combat_solver_settings.json");
    Godot.ProjectSettings.GlobalizePathOverride = _ => tempSettingsPath;

    foreach (var loadCase in new (int Version, int InputSeconds, int ExpectedSeconds)[]
    {
        (248, 17, 17),
        (249, 60, 60),
        (250, 30, 30),
        (251, 47, 47),
    })
    {
        File.WriteAllText(
            tempSettingsPath,
            $$"""
            {
              "performanceMigrationVersion": {{loadCase.Version}},
              "useRustCombatKernel": true,
              "maxCombatSolveSeconds": {{loadCase.InputSeconds}}
            }
            """);
        SolverSettings.Load();
        SolverSettingsSnapshot loadedSnapshot = SolverSettings.Capture();
        Check(!SolverSettings.Current.UseRustCombatKernel
            && !loadedSnapshot.UseRustCombatKernel
            && SolverSettings.Current.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
            && SolverSettings.Current.MaxCombatSolveSeconds == loadCase.ExpectedSeconds
            && loadedSnapshot.MaxCombatSolveSeconds == loadCase.ExpectedSeconds,
            $"SolverSettings.Load() failed for v{loadCase.Version}/{loadCase.InputSeconds}s.");

        using JsonDocument persistedDoc = JsonDocument.Parse(File.ReadAllText(tempSettingsPath));
        Check(persistedDoc.RootElement.TryGetProperty("useRustCombatKernel", out JsonElement rustProp)
            && rustProp.ValueKind == JsonValueKind.False,
            $"SolverSettings.Load() must persist useRustCombatKernel=false for v{loadCase.Version}.");
        Check(persistedDoc.RootElement.TryGetProperty("maxCombatSolveSeconds", out JsonElement solveProp)
            && solveProp.GetInt32() == loadCase.ExpectedSeconds,
            $"SolverSettings.Load() must preserve maxCombatSolveSeconds={loadCase.ExpectedSeconds} for v{loadCase.Version}.");
        Check(persistedDoc.RootElement.TryGetProperty("performanceMigrationVersion", out JsonElement verProp)
            && verProp.GetInt32() == SolverSettings.CurrentPerformanceMigrationVersion,
            $"SolverSettings.Load() must persist performanceMigrationVersion={SolverSettings.CurrentPerformanceMigrationVersion} for v{loadCase.Version}.");
    }
}
finally
{
    Godot.ProjectSettings.GlobalizePathOverride = previousGlobalize;
    if (Directory.Exists(tempSettingsDir))
        Directory.Delete(tempSettingsDir, recursive: true);
}

// 4. Validation bounds & JSON round-trip.
foreach (int validSeconds in new[] { 1, 30, 300, 600 })
{
    SolverSettingsData custom = liveDefaults with { MaxCombatSolveSeconds = validSeconds };
    SolverSettings.ApplyForTesting(custom);
    SolverSettingsSnapshot snap = SolverSettings.Capture();
    SolverSettingsData roundTripped = SolverSettings.RoundTripForTesting(custom);
    Check(snap.MaxCombatSolveSeconds == validSeconds
        && snap.Profile.SoftTimeBudgetMilliseconds == validSeconds * 1_000
        && roundTripped.MaxCombatSolveSeconds == validSeconds,
        $"Valid solve seconds {validSeconds} failed round-trip or capture.");
}
CheckThrows<InvalidDataException>(
    () => SolverSettings.ApplyForTesting(liveDefaults with { MaxCombatSolveSeconds = 0 }),
    "MaxCombatSolveSeconds = 0 must be rejected.");
CheckThrows<InvalidDataException>(
    () => SolverSettings.ApplyForTesting(liveDefaults with { MaxCombatSolveSeconds = 601 }),
    "MaxCombatSolveSeconds = 601 must be rejected.");

// 4b. Retain-card-randomness rules: default off, mutual exclusion, unknown cards and round-trip.
Check(fresh.RetainCardRandomnessRules.Length == 0,
    "RetainCardRandomnessRules must default to an empty (both options off) list.");
Check(RetainCardRandomnessPolicy.SupportedCardIds.Contains("DISCOVERY", StringComparer.Ordinal)
    && RetainCardRandomnessPolicy.SupportedCardIds.Contains("ABUNDANCE", StringComparer.Ordinal)
    && RetainCardRandomnessPolicy.SupportedCardIds.Contains("SPLASH", StringComparer.Ordinal)
    && RetainCardRandomnessPolicy.ResolveHotCardId("SPLASH")
        == CombatSolver.HotKernel.HotCustomCardId.Splash,
    "Retain-card-randomness supported cards must include DISCOVERY, ABUNDANCE, and SPLASH.");
SolverSettingsData retainRules = liveDefaults with
{
    RetainCardRandomnessRules =
    [
        new RetainCardRandomnessRule("DISCOVERY", PauseOnChoice: false, NeverPlay: true),
        new RetainCardRandomnessRule("ABUNDANCE", PauseOnChoice: true, NeverPlay: false),
    ],
};
SolverSettings.ApplyForTesting(retainRules);
SolverSettingsSnapshot retainSnapshot = SolverSettings.Capture();
SolverSettingsData retainRoundTripped = SolverSettings.RoundTripForTesting(retainRules);
Check(retainSnapshot.RetainCardRandomnessRules.SequenceEqual(retainRules.RetainCardRandomnessRules)
    && retainRoundTripped.RetainCardRandomnessRules.SequenceEqual(retainRules.RetainCardRandomnessRules)
    && RetainCardRandomnessPolicy.NeverPlay(retainSnapshot.RetainCardRandomnessRules, "DISCOVERY")
    && RetainCardRandomnessPolicy.PauseOnChoice(retainSnapshot.RetainCardRandomnessRules, "ABUNDANCE"),
    "RetainCardRandomnessRules must survive capture and JSON round-trip.");
CheckThrows<InvalidDataException>(
    () => SolverSettings.ApplyForTesting(liveDefaults with
    {
        RetainCardRandomnessRules =
        [
            new RetainCardRandomnessRule("DISCOVERY", PauseOnChoice: true, NeverPlay: true),
        ],
    }),
    "PauseOnChoice and NeverPlay must not both be enabled for one card.");
CheckThrows<InvalidDataException>(
    () => SolverSettings.ApplyForTesting(liveDefaults with
    {
        RetainCardRandomnessRules =
        [
            new RetainCardRandomnessRule("UNKNOWN_CARD", PauseOnChoice: false, NeverPlay: true),
        ],
    }),
    "Unknown retain-card-randomness cards must be rejected.");
SolverSettings.ApplyForTesting(liveDefaults);

// 5. UI bilingual copy & SpinBox range wiring stay aligned with 300s default / 1..600s bounds.
string repoRoot = ResolveRepoRoot();
string perfPanelText = File.ReadAllText(Path.Combine(repoRoot, "src", "UI", "SolverSettingsPanel.Performance.cs"));
string englishJsonText = File.ReadAllText(Path.Combine(repoRoot, "src", "UI", "English.json"));
Dictionary<string, string> englishCatalog = JsonSerializer.Deserialize<Dictionary<string, string>>(englishJsonText)
    ?? throw new InvalidOperationException("Failed to deserialize src/UI/English.json.");

const string expectedTooltipZh = "单次求解的时间预算，默认 300 秒（范围 1–600 秒）。下次搜索生效。";
const string expectedTooltipEn = "Time budget for a single solve. Defaults to 300 seconds (range 1–600). Applies to the next search.";

Check(perfPanelText.Contains($"SolverText.Get(\"{expectedTooltipZh}\")", StringComparison.Ordinal),
    "SolverSettingsPanel.Performance.cs is missing the updated 300s default tooltip.");
Check(!perfPanelText.Contains("默认 30 秒", StringComparison.Ordinal),
    "SolverSettingsPanel.Performance.cs still contains stale '默认 30 秒' text.");
Check(perfPanelText.Contains("MinValue = SolverSettings.MinimumMaxCombatSolveSeconds", StringComparison.Ordinal)
    && perfPanelText.Contains("MaxValue = SolverSettings.MaximumMaxCombatSolveSeconds", StringComparison.Ordinal),
    "MaxCombatSolveSeconds SpinBox must bind MinValue/MaxValue to SolverSettings bounds.");
Check(englishCatalog.TryGetValue(expectedTooltipZh, out string? actualTooltipEn)
    && string.Equals(actualTooltipEn, expectedTooltipEn, StringComparison.Ordinal),
    $"src/UI/English.json mismatch for 300s tooltip: got '{actualTooltipEn}'.");
Check(!englishCatalog.ContainsKey("单次求解的时间预算，默认 30 秒（范围 1–600 秒）。下次搜索生效。"),
    "src/UI/English.json still contains stale 30s tooltip key.");

// 6. Rust backend player entry is removed from Performance settings UI & retired toggle keys cleaned from English.json.
Check(!perfPanelText.Contains("_useRustCombatKernel", StringComparison.Ordinal)
    && !perfPanelText.Contains("Rust 战斗内核", StringComparison.Ordinal),
    "SolverSettingsPanel.Performance.cs must not expose the Rust combat kernel toggle.");
foreach (Match match in Regex.Matches(perfPanelText, @"SolverText\.Get\(\s*""((?:\\.|[^""\\])*)""\s*\)"))
{
    string key = JsonSerializer.Deserialize<string>("\"" + match.Groups[1].Value + "\"")!;
    Check(englishCatalog.ContainsKey(key),
        $"Missing English.json key for SolverText.Get in SolverSettingsPanel.Performance.cs: '{key}'.");
}
foreach (string retiredRustUiKey in new[]
{
    "Rust 战斗内核（实验性）",
    "实验功能，默认关闭。手动开启后，受支持的战斗会先尝试 Rust。回退时 C# 使用完整的原始预算，整次搜索可能超过单次 C# 求解的时间上限。",
    "Rust 战斗内核（实验性）已启用，下次搜索生效",
    "已关闭战斗内 Rust 内核，将使用 HotKernel 引擎",
})
{
    Check(!englishCatalog.ContainsKey(retiredRustUiKey),
        $"src/UI/English.json still contains retired Rust settings toggle key: '{retiredRustUiKey}'.");
}

// 7. Retain-card-randomness growth-panel copy is present and translated.
string growthPanelText = File.ReadAllText(Path.Combine(repoRoot, "src", "UI", "SolverGrowthStrategyPanel.cs"));
foreach (string key in new[]
{
    "保留卡牌随机数",
    "不打出以下所有牌",
    "选牌时暂停",
    "不打出该卡牌",
})
{
    Check(growthPanelText.Contains(key, StringComparison.Ordinal)
        && englishCatalog.ContainsKey(key),
        $"Retain-card-randomness UI key '{key}' must be used by SolverGrowthStrategyPanel.cs and present in English.json.");
}
Check(growthPanelText.Contains("OnRetainCardsNeverPlayAllToggled", StringComparison.Ordinal)
    && growthPanelText.Contains("RetainCardNeverPlayAll", StringComparison.Ordinal)
    && growthPanelText.Contains("RefreshRetainCardsNeverPlayAllState", StringComparison.Ordinal),
    "SolverGrowthStrategyPanel must expose the all-cards never-play switch and keep it in sync with individual cards.");

Console.WriteLine($"SOLVER_SETTINGS_DEFAULTS_CHECKS_OK assertions={passed} defaultSeconds={ExpectedDefaultSeconds}");

static string ResolveRepoRoot()
{
    DirectoryInfo? dir = new(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "CombatSolver.csproj")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate CombatSolver.csproj from test output directory.");
}
