using System.Text.Json;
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

// 2. Fresh defaults resolve to 300s everywhere (data, live defaults, snapshot, profile, SearchPolicySnapshot).
SolverSettingsData fresh = new();
Check(fresh.MaxCombatSolveSeconds == ExpectedDefaultSeconds,
    $"new SolverSettingsData().MaxCombatSolveSeconds expected {ExpectedDefaultSeconds}, got {fresh.MaxCombatSolveSeconds}.");

SolverSettingsData liveDefaults = SolverSettings.CreateLiveDefaults();
Check(liveDefaults.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && liveDefaults.PerformanceMigrationVersion == SolverSettings.CurrentPerformanceMigrationVersion
    && !liveDefaults.UseRustCombatKernel,
    $"CreateLiveDefaults unexpected: solve={liveDefaults.MaxCombatSolveSeconds}, ver={liveDefaults.PerformanceMigrationVersion}, rust={liveDefaults.UseRustCombatKernel}.");

SolverSettings.ApplyForTesting(liveDefaults);
SolverSettingsSnapshot capturedDefaults = SolverSettings.Capture();
Check(capturedDefaults.MaxCombatSolveSeconds == ExpectedDefaultSeconds
    && capturedDefaults.Profile.SoftTimeBudgetMilliseconds == ExpectedDefaultMilliseconds,
    $"Captured default settings unexpected: solve={capturedDefaults.MaxCombatSolveSeconds}, budgetMs={capturedDefaults.Profile.SoftTimeBudgetMilliseconds}.");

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
    && migratedV249Default.UseRustCombatKernel,
    $"v249 default 30s should migrate to {ExpectedDefaultSeconds}s while preserving Rust opt-in, got solve={migratedV249Default.MaxCombatSolveSeconds}, rust={migratedV249Default.UseRustCombatKernel}.");

SolverSettingsData migratedV249Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(
    fresh with { PerformanceMigrationVersion = 249, MaxCombatSolveSeconds = 60, UseRustCombatKernel = true });
Check(migratedV249Custom.MaxCombatSolveSeconds == 60
    && migratedV249Custom.UseRustCombatKernel,
    $"v249 custom 60s should be preserved along with Rust opt-in, got solve={migratedV249Custom.MaxCombatSolveSeconds}, rust={migratedV249Custom.UseRustCombatKernel}.");

SolverSettingsData explicitCurrent30 = liveDefaults with { MaxCombatSolveSeconds = 30, UseRustCombatKernel = true };
SolverSettingsData reMigratedExplicit30 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(explicitCurrent30);
Check(reMigratedExplicit30 == explicitCurrent30
    && reMigratedExplicit30.MaxCombatSolveSeconds == 30
    && reMigratedExplicit30.UseRustCombatKernel,
    "Current migration version must preserve an explicit player choice of 30s and Rust opt-in.");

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

// 4b. ShowWorldlineVisualizer defaults true, legacy JSON without the key defaults true, and false persists across round-trip.
Check(fresh.ShowWorldlineVisualizer, "new SolverSettingsData().ShowWorldlineVisualizer must default to true.");
Check(liveDefaults.ShowWorldlineVisualizer, "CreateLiveDefaults().ShowWorldlineVisualizer must default to true.");
Check(migratedV246.ShowWorldlineVisualizer,
    "Legacy settings JSON missing 'showWorldlineVisualizer' must safely default to true.");
SolverSettingsData emptyObjectLoaded = SolverSettings.DeserializeForTesting("{}");
Check(emptyObjectLoaded.ShowWorldlineVisualizer,
    "Empty settings JSON missing 'showWorldlineVisualizer' must default to true.");
SolverSettingsData disabledWing = liveDefaults with { ShowWorldlineVisualizer = false };
SolverSettings.ApplyForTesting(disabledWing);
string serializedDisabledWing = System.Text.Encoding.UTF8.GetString(SolverSettings.CaptureSerializedSettings());
Check(serializedDisabledWing.Contains("\"showWorldlineVisualizer\": false", StringComparison.Ordinal),
    "Serialized settings must persist camelCase key 'showWorldlineVisualizer': false.");
SolverSettingsData roundTrippedDisabledWing = SolverSettings.RoundTripForTesting(disabledWing);
Check(!roundTrippedDisabledWing.ShowWorldlineVisualizer,
    "ShowWorldlineVisualizer = false must persist across JSON round-trip.");
SolverSettingsData roundTrippedEnabledWing = SolverSettings.RoundTripForTesting(disabledWing with { ShowWorldlineVisualizer = true });
Check(roundTrippedEnabledWing.ShowWorldlineVisualizer,
    "ShowWorldlineVisualizer = true must persist across JSON round-trip.");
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
