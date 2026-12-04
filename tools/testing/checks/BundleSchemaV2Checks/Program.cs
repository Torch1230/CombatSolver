using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CombatSolver;

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException($"FAIL {message}");
}

string repoRoot = ResolveRepositoryRoot();

// =========================================================================
// 1. LoadedAssemblyClassifier: pure vanilla (0 false positives) + 1,500+ DMDASM filtering
// =========================================================================
{
    List<LoadedAssemblyDescriptor> vanilla =
    [
        new("System.Private.CoreLib", "9.0.0.0", @"C:\game\System.Private.CoreLib.dll", false),
        new("System.Linq", "9.0.0.0", @"C:\game\System.Linq.dll", false),
        new("Microsoft.CSharp", "9.0.0.0", @"C:\game\Microsoft.CSharp.dll", false),
        new("netstandard", "2.1.0.0", @"C:\game\netstandard.dll", false),
        new("mscorlib", "4.0.0.0", @"C:\game\mscorlib.dll", false),
        new("WindowsBase", "9.0.0.0", @"C:\game\WindowsBase.dll", false),
        new("GodotSharp", "4.5.1.0", @"C:\game\GodotSharp.dll", false),
        new("0Harmony", "2.3.3.0", @"C:\game\0Harmony.dll", false),
        new("HarmonySharedState", "0.0.0.0", "", false),
        new("MonoMod.Core", "1.1.0.0", @"C:\game\MonoMod.Core.dll", false),
        new("MonoMod.Utils.Cil.ILGeneratorProxy", "0.0.0.0", "", false),
        new("Mono.Cecil", "0.11.5.0", @"C:\game\Mono.Cecil.dll", false),
        new("sts2", "0.114.0.0", @"C:\game\sts2.dll", false),
        new("Steamworks.NET", "20.2.0.0", @"C:\game\Steamworks.NET.dll", false),
        new("Sentry", "4.0.0.0", @"C:\game\Sentry.dll", false),
        new("Sentry.Godot", "4.0.0.0", @"C:\game\Sentry.Godot.dll", false),
        new("SmartFormat", "3.0.0.0", @"C:\game\SmartFormat.dll", false),
        new("SmartFormat.ZString", "3.0.0.0", @"C:\game\SmartFormat.ZString.dll", false),
        new("SharpGen.Runtime", "2.1.0.0", @"C:\game\SharpGen.Runtime.dll", false),
        new("Vortice.DirectX", "3.5.0.0", @"C:\game\Vortice.DirectX.dll", false),
        new("JetBrains.Annotations", "42.42.42.42", @"C:\game\JetBrains.Annotations.dll", false),
        new("Newtonsoft.Json", "13.0.0.0", @"C:\game\Newtonsoft.Json.dll", false),
        new("Krafs.Publicizer", "2.3.0.0", "", false),
        new("CombatSolver", "1.0.8.0", @"D:\Steam\steamapps\common\Slay the Spire 2\mods\CombatSolver\CombatSolver.dll", false, false),
        new("STS2-RitsuLib", "0.6.16.0", @"D:\Steam\steamapps\workshop\content\2868840\3747602295\STS2-RitsuLib.dll", false, false),
        new("STS2-RitsuLib.Loader", "0.6.16.0", "", false, false),
        new("STS2-RitsuLib.Runtime", "0.6.16.0", @"D:\Steam\steamapps\workshop\content\2868840\3747602295\compat\0.114.0\STS2-RitsuLib.Runtime.dll", false, false),
        new("BaseLib", "0.2.0.0", @"D:\Steam\steamapps\workshop\content\2868840\123456\BaseLib.dll", false, false),
        new("BaseLibCompatibilityHelper", "0.2.0.0", "", false, false),
        new("Anonymously Hosted DynamicMethods Assembly", "0.0.0.0", "", true),
        new("DynamicProxyGenAssembly2", "0.0.0.0", "", false),
    ];
    for (int i = 0; i < 1550; i++)
        vanilla.Add(new($"DMDASM.{i:X8}.Cecil", "0.0.0.0", "", false));

    EnvironmentClassification result = LoadedAssemblyClassifier.Classify(
        vanilla,
        platformOs: "Windows",
        osDescription: "Microsoft Windows NT 10.0.26100.0",
        processArchitecture: "X64",
        isMobilePlatform: false,
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);

    Check(result.FilteredDynamicPatchAssemblyCount == 1552,
        $"Expected 1552 dynamic/DMDASM assemblies filtered, got {result.FilteredDynamicPatchAssemblyCount}.");
    Check(result.FilteredSystemAssemblyCount == 24,
        $"Expected 24 system assemblies filtered, got {result.FilteredSystemAssemblyCount}.");
    Check(result.NonSystemModCount == 0, $"Pure vanilla must have 0 nonSystemModCount, got {result.NonSystemModCount}.");
    Check(result.ThirdPartyMods.Length == 0, "Pure vanilla must have empty thirdPartyMods.");
    Check(result.NonSystemThirdPartyAssemblies.Length == 0, "Pure vanilla must have empty nonSystemThirdPartyAssemblies.");
    Check(result.SuspiciousAssemblies.Length == 0, "Pure vanilla must have empty suspiciousAssemblies.");
    Check(result.SuspiciousEnvFlags.Length == 0, "Pure vanilla must have empty suspiciousEnvFlags.");
    Check(!result.IsMobile && !result.HasNonVanillaOrSuspiciousEnvironment, "Pure vanilla must stay clean.");
    Check(result.InstalledMods.Length == 5 && result.InstalledMods.All(static mod => mod.IsKnownFramework),
        "Known frameworks (STS2-RitsuLib*, BaseLib*) must be classified as framework installedMods.");
    Check(result.FilteredLoadedAssemblies.All(static item => !item.Name.StartsWith("DMDASM.", StringComparison.OrdinalIgnoreCase)),
        "Filtered loadedAssemblies must never include DMDASM entries.");
    Check(CombatBugReportDescription.EvaluateUploadGuidance(true, result),
        "Pure vanilla must allow player upload guidance.");
    Console.WriteLine("PASS LoadedAssemblyClassifier: pure vanilla 0 false positives + 1,552 DMDASM/dynamic filtered");
}

// =========================================================================
// 2. LoadedAssemblyClassifier: trainer, mobile, timeline hooks, third-party content & modelHash mismatch
// =========================================================================
{
    EnvironmentClassification trainer = LoadedAssemblyClassifier.Classify(
        [
            new("sts2", "0.114.0.0", @"C:\game\sts2.dll", false),
            new("TrDotNetIPC_4", "1.0.0.0", "", false),
        ],
        platformOs: "Windows",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    Check(trainer.NonSystemModCount == 1
        && trainer.ThirdPartyMods.SequenceEqual(["TrDotNetIPC_4"])
        && trainer.NonSystemThirdPartyAssemblies.Select(static a => a.Name).SequenceEqual(["TrDotNetIPC_4"])
        && trainer.SuspiciousAssemblies.SequenceEqual(["TrDotNetIPC_4"])
        && trainer.SuspiciousEnvFlags.SequenceEqual([LoadedAssemblyClassifier.FlagTrainerIpc])
        && !CombatBugReportDescription.EvaluateUploadGuidance(true, trainer),
        "TrDotNetIPC_4 must be detected as trainer_ipc and suppress clean upload guidance.");

    EnvironmentClassification mobileByAssembly = LoadedAssemblyClassifier.Classify(
        [
            new("sts2", "0.114.0.0", "/app/sts2.dll", false),
            new("STS2Mobile", "1.2.0.0", "", false),
        ],
        platformOs: "Linux",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    Check(mobileByAssembly.IsMobile
        && mobileByAssembly.SuspiciousAssemblies.Contains("STS2Mobile")
        && mobileByAssembly.SuspiciousEnvFlags.Contains(LoadedAssemblyClassifier.FlagMobilePort)
        && !CombatBugReportDescription.EvaluateUploadGuidance(true, mobileByAssembly),
        "STS2Mobile must set isMobile=true and mobile_port.");

    EnvironmentClassification mobileByOs = LoadedAssemblyClassifier.Classify(
        [new("sts2", "0.114.0.0", "/app/sts2.dll", false)],
        platformOs: "Android",
        isMobilePlatform: true,
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    Check(mobileByOs.PlatformOs == "Android"
        && mobileByOs.IsMobile
        && mobileByOs.SuspiciousEnvFlags.SequenceEqual([LoadedAssemblyClassifier.FlagMobilePort]),
        "Android platform must set isMobile=true and mobile_port.");

    EnvironmentClassification timelineMods = LoadedAssemblyClassifier.Classify(
        [
            new("HoldYourTurn", "1.0.0.0", @"D:\Steam\steamapps\workshop\content\2868840\111\HoldYourTurn.dll", false),
            new("UndoAndRestart", "1.1.0.0", @"D:\Steam\steamapps\common\Slay the Spire 2\mods\UndoAndRestart\UndoAndRestart.dll", false),
        ],
        platformOs: "Windows",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    Check(timelineMods.NonSystemModCount == 2
        && timelineMods.ThirdPartyMods.SequenceEqual(["HoldYourTurn", "UndoAndRestart"])
        && timelineMods.SuspiciousAssemblies.SequenceEqual(["HoldYourTurn", "UndoAndRestart"])
        && timelineMods.SuspiciousEnvFlags.SequenceEqual([LoadedAssemblyClassifier.FlagTimelineOrTurnHookMod])
        && timelineMods.InstalledMods.Single(static m => m.Name == "HoldYourTurn").Source == "workshop"
        && timelineMods.InstalledMods.Single(static m => m.Name == "UndoAndRestart").Source == "mods",
        "HoldYourTurn and UndoAndRestart must be flagged as timeline_or_turn_hook_mod.");

    EnvironmentClassification thirdPartyContent = LoadedAssemblyClassifier.Classify(
        [
            new("DownfallContentMod", "2.0.0.0", @"D:\Steam\steamapps\workshop\content\2868840\999\DownfallContentMod.dll", false, AffectsGameplay: true),
            new("DamageMeter", "1.0.0.0", @"D:\Steam\steamapps\workshop\content\2868840\888\DamageMeter.dll", false, AffectsGameplay: false),
        ],
        platformOs: "Windows",
        modelIdHash: 1111111111u,
        expectedVanillaModelIdHash: null,
        modelHashMatchesVanilla: false,
        vanillaContentGatePassed: false);
    Check(thirdPartyContent.NonSystemModCount == 2
        && thirdPartyContent.ThirdPartyMods.SequenceEqual(["DamageMeter", "DownfallContentMod"])
        && thirdPartyContent.SuspiciousEnvFlags.SequenceEqual([
            LoadedAssemblyClassifier.FlagModelHashMismatch,
            LoadedAssemblyClassifier.FlagThirdPartyContent,
        ]),
        "Third-party gameplay mod + modelHash mismatch must emit model_hash_mismatch and third_party_content.");

    EnvironmentClassification cosmeticOnly = LoadedAssemblyClassifier.Classify(
        [
            new("DamageMeter", "1.0.0.0", @"D:\Steam\steamapps\workshop\content\2868840\888\DamageMeter.dll", false, AffectsGameplay: false),
        ],
        platformOs: "Windows",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    Check(cosmeticOnly.NonSystemModCount == 1
        && cosmeticOnly.ThirdPartyMods.SequenceEqual(["DamageMeter"])
        && cosmeticOnly.SuspiciousEnvFlags.Length == 0
        && CombatBugReportDescription.EvaluateUploadGuidance(true, cosmeticOnly),
        "Cosmetic/UI mod declaring affects_gameplay=false must appear in thirdPartyMods without false suspiciousEnvFlags.");
    Console.WriteLine("PASS LoadedAssemblyClassifier: TrDotNetIPC_4 / STS2Mobile / Android / HoldYourTurn / UndoAndRestart / third_party_content / model_hash_mismatch");
}

// =========================================================================
// 3. environment.json v3: zero DMDASM noise, zero absolute location fields
// =========================================================================
{
    EnvironmentClassification env = LoadedAssemblyClassifier.Classify(
        [
            new("System.Runtime", "9.0.0.0", @"C:\Windows\System.Runtime.dll", false),
            new("DMDASM.CAFEBABE.Cecil", "0.0.0.0", "", false),
            new("STS2-RitsuLib", "0.6.16.0", @"D:\Steam\steamapps\workshop\content\2868840\3747602295\STS2-RitsuLib.dll", false, false),
            new("HoldYourTurn", "1.0.0.0", @"D:\Steam\steamapps\workshop\content\2868840\111\HoldYourTurn.dll", false, true),
        ],
        platformOs: "Windows",
        osDescription: "Microsoft Windows NT 10.0.26100.0",
        processArchitecture: "X64",
        isMobilePlatform: false,
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);

    string envJsonCompact = LoadedAssemblyClassifier.SerializeEnvironmentV3Json(
        env, DateTimeOffset.UtcNow, "1.0.8.0", "SlayTheSpire2.exe", "SlayTheSpire2",
        "Microsoft Windows NT 10.0.26100.0", ".NET 9.0.0", includeDetailedSystemAssemblies: false);
    using JsonDocument envDoc = JsonDocument.Parse(envJsonCompact);
    JsonElement envRoot = envDoc.RootElement;
    Check(envRoot.GetProperty("schemaVersion").GetInt32() == 3, "environment.json must be schemaVersion=3.");
    Check(envRoot.GetProperty("filteredDynamicPatchAssemblyCount").GetInt32() == 1, "environment.json must count filtered DMDASM.");
    Check(envRoot.GetProperty("filteredSystemAssemblyCount").GetInt32() == 1, "environment.json must count filtered system assemblies.");
    Check(envRoot.GetProperty("loadedSystemAssemblies").ValueKind == JsonValueKind.Null,
        "loadedSystemAssemblies must be null when detailed diagnostic logs are off.");
    JsonElement loadedAssemblies = envRoot.GetProperty("loadedAssemblies");
    Check(loadedAssemblies.GetArrayLength() == 2, "loadedAssemblies must exclude system and DMDASM entries.");
    foreach (JsonElement item in loadedAssemblies.EnumerateArray())
        Check(!item.TryGetProperty("location", out _), "environment.json loadedAssemblies must not expose local path location.");
    Check(!envJsonCompact.Contains(@"D:\Steam", StringComparison.OrdinalIgnoreCase),
        "environment.json v3 must never leak absolute local paths.");

    string envJsonDetailed = LoadedAssemblyClassifier.SerializeEnvironmentV3Json(
        env, DateTimeOffset.UtcNow, "1.0.8.0", "SlayTheSpire2.exe", "SlayTheSpire2",
        "Microsoft Windows NT 10.0.26100.0", ".NET 9.0.0", includeDetailedSystemAssemblies: true);
    using JsonDocument envDetailedDoc = JsonDocument.Parse(envJsonDetailed);
    Check(envDetailedDoc.RootElement.GetProperty("loadedSystemAssemblies").GetArrayLength() == 1,
        "loadedSystemAssemblies must be populated when detailed diagnostic logs are on.");
    Console.WriteLine("PASS environment.json v3: clean separation, zero DMDASM noise, zero path leaks");
}

// =========================================================================
// 4. triage-summary.json: required fields, nested RFC blocks, log parsing & <4 KiB bound
// =========================================================================
{
    byte[] mixedLog = Encoding.UTF8.GetBytes(
        "{\"time\":1700000001000,\"level\":\"info\",\"message\":\"boot\"}\n" +
        "{\"Time\":1700000002000,\"Level\":\"error\",\"Message\":\"[CombatSolver/Test] SEARCH_FAILURE exception=System.InvalidOperationException: sample error\"}\n");
    TriageFirstError? firstError = LoadedAssemblyClassifier.ExtractFirstErrorFromJsonLines(mixedLog, "sess1:4");
    Check(firstError is { TimeUtcMs: 1700000002000, Level: "error", ExceptionType: "System.InvalidOperationException", CheckpointId: "sess1:4" },
        "ExtractFirstErrorFromJsonLines must parse error entries case-insensitively and extract exceptionType.");

    EnvironmentClassification env = LoadedAssemblyClassifier.Classify(
        [
            new("STS2-RitsuLib", "0.6.16.0", "/workshop/content/1/STS2-RitsuLib.dll", false, false),
            new("HoldYourTurn", "1.0.0.0", "/workshop/content/2/HoldYourTurn.dll", false, true),
        ],
        platformOs: "Windows",
        osDescription: "Microsoft Windows NT 10.0.26100.0",
        processArchitecture: "X64",
        isMobilePlatform: false,
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);

    string triageJson = LoadedAssemblyClassifier.SerializeTriageSummaryJson(new TriageSummaryInput(
        ReportId: "446ee9ed1234567890abcdef12345678",
        CreatedAt: DateTimeOffset.Parse("2026-12-04T03:47:12Z"),
        ModVersion: "1.0.8",
        GameVersion: "0.114.0",
        GameCommit: "a1b2c3d",
        SessionId: "8f2a9999",
        CharacterId: "DEFECT",
        EncounterId: "QUEEN_BOSS",
        EncounterType: "Boss",
        GameMode: "Dread",
        Ascension: 10,
        Act: 3,
        Floor: 48,
        Seed: "4X9K1234",
        ControlMode: "solver_only",
        Environment: env,
        EngineBackend: "csharp",
        SearchesStarted: 6,
        ContinuationsReused: 4,
        RoutesRestored: 1,
        SolverDeployCount: 5,
        LastSolverDeployedTurn: 5,
        PlayerActionCount: 0,
        SolverActionCount: 37,
        SystemActionCount: 8,
        RecordingComplete: true,
        RecordingIncompleteReason: null,
        DefaultCheckpointId: "8f2a9999:5",
        StateMismatchReplans: 1,
        DeploymentDriftReplans: 0,
        ContinuationMissingReplans: 2,
        PlanExhaustedReplans: 0,
        ManualDivergenceReplans: 0,
        IssueKinds: ["SearchFailure"],
        PrimaryIssueSummary: "SearchFailure: InvalidOperationException：sample error",
        WorldlineVerdict: "Improved",
        WorldlineDeltaCenti: 400,
        FirstError: firstError,
        PlayerHasNote: true));

    int triageBytes = Encoding.UTF8.GetByteCount(triageJson);
    Check(triageBytes <= LoadedAssemblyClassifier.MaxTriageSummaryBytes,
        $"triage-summary.json must stay <= 4096 bytes, got {triageBytes}.");

    using JsonDocument triageDoc = JsonDocument.Parse(triageJson);
    JsonElement root = triageDoc.RootElement;
    string[] requiredTopFields =
    [
        "schemaVersion", "sessionId", "modVersion", "gameVersion", "gameMode", "engineBackend",
        "modelIdHash", "modelHashMatchesVanilla", "platformOs", "isMobile", "nonSystemModCount",
        "thirdPartyMods", "suspiciousEnvFlags", "solverDeployCount", "solverActionCount",
        "playerActionCount", "unexpectedReplans", "issues", "primaryFailureSummary", "worldlineDelta",
        "combat", "environment", "execution", "signals",
    ];
    foreach (string field in requiredTopFields)
        Check(root.TryGetProperty(field, out _), $"triage-summary.json missing required property '{field}'.");
    Check(root.GetProperty("schemaVersion").GetInt32() == 1, "triage-summary.json schemaVersion must be 1.");
    Check(root.GetProperty("gameMode").GetString() == "Dread", "triage-summary.json gameMode mismatch.");
    Check(root.GetProperty("engineBackend").GetString() == "csharp", "triage-summary.json engineBackend mismatch.");
    Check(root.GetProperty("solverDeployCount").GetInt32() == 5, "triage-summary.json solverDeployCount mismatch.");
    Check(root.GetProperty("solverActionCount").GetInt32() == 37, "triage-summary.json solverActionCount mismatch.");
    Check(root.GetProperty("playerActionCount").GetInt32() == 0, "triage-summary.json playerActionCount mismatch.");
    Check(root.GetProperty("unexpectedReplans").GetInt32() == 1, "triage-summary.json unexpectedReplans mismatch.");
    Check(root.GetProperty("worldlineDelta").GetInt64() == 400, "triage-summary.json worldlineDelta mismatch.");
    Check(root.GetProperty("execution").GetProperty("hasSolverDeploy").GetBoolean(), "hasSolverDeploy must be true.");
    Check(!root.GetProperty("execution").GetProperty("isPureManual").GetBoolean(), "isPureManual must be false.");
    Check(root.GetProperty("signals").GetProperty("worldlineDeltaCenti").GetInt64() == 400, "signals.worldlineDeltaCenti mismatch.");

    // Stress test: 200 third-party mods must STILL serialize <= 4096 UTF-8 bytes with intact counts & flags
    LoadedAssemblyDescriptor[] manyMods = Enumerable.Range(0, 200)
        .Select(i => new LoadedAssemblyDescriptor(
            $"VeryLongThirdPartyContentModNameNumber_{i:D4}",
            "1.2.3.4",
            $"/workshop/content/2868840/{100000 + i}/mod.dll",
            false,
            true))
        .ToArray();
    EnvironmentClassification heavyEnv = LoadedAssemblyClassifier.Classify(
        manyMods, "Windows", modelIdHash: 999u, modelHashMatchesVanilla: false, vanillaContentGatePassed: false);
    string heavyTriageJson = LoadedAssemblyClassifier.SerializeTriageSummaryJson(new TriageSummaryInput(
        ReportId: "446ee9ed1234567890abcdef12345678",
        CreatedAt: DateTimeOffset.UtcNow,
        ModVersion: "1.0.8",
        GameVersion: "0.114.0",
        GameCommit: "a1b2c3d",
        SessionId: "heavy-session",
        CharacterId: "IRONCLAD",
        EncounterId: "LAGAVULIN",
        EncounterType: "Elite",
        GameMode: "Standard",
        Ascension: 20,
        Act: 1,
        Floor: 12,
        Seed: "SEED1234",
        ControlMode: "manual_plus_solver",
        Environment: heavyEnv,
        EngineBackend: "rust_fallback",
        SearchesStarted: 2,
        ContinuationsReused: 0,
        RoutesRestored: 0,
        SolverDeployCount: 0,
        LastSolverDeployedTurn: null,
        PlayerActionCount: 15,
        SolverActionCount: 0,
        SystemActionCount: 3,
        RecordingComplete: true,
        RecordingIncompleteReason: null,
        DefaultCheckpointId: "heavy-session:2",
        StateMismatchReplans: 0,
        DeploymentDriftReplans: 0,
        ContinuationMissingReplans: 0,
        PlanExhaustedReplans: 0,
        ManualDivergenceReplans: 1,
        IssueKinds: ["SearchFailure", "DeploymentFailure"],
        PrimaryIssueSummary: new string('X', 600),
        WorldlineVerdict: null,
        WorldlineDeltaCenti: null,
        FirstError: new TriageFirstError(1700000000000, "error", "System.InvalidOperationException", new string('E', 600), "heavy-session:1"),
        PlayerHasNote: false));
    int heavyBytes = Encoding.UTF8.GetByteCount(heavyTriageJson);
    Check(heavyBytes <= LoadedAssemblyClassifier.MaxTriageSummaryBytes,
        $"200-mod stress triage-summary.json exceeded 4096 bytes ({heavyBytes} bytes).");
    using JsonDocument heavyDoc = JsonDocument.Parse(heavyTriageJson);
    Check(heavyDoc.RootElement.GetProperty("nonSystemModCount").GetInt32() == 200,
        "200-mod stress triage-summary.json must preserve exact nonSystemModCount=200.");
    Check(heavyDoc.RootElement.GetProperty("execution").GetProperty("isPureManual").GetBoolean(),
        "0 deploys + 0 solver actions + 15 player actions must mark isPureManual=true.");
    Console.WriteLine($"PASS triage-summary.json: schema complete ({triageBytes} B normal, {heavyBytes} B 200-mod stress <= 4096 B)");
}

// =========================================================================
// 5. report.json: v2 backward compatibility + combat.{gameMode,engineBackend} + triage scalar block
// =========================================================================
{
    EnvironmentClassification env = LoadedAssemblyClassifier.Classify(
        [new("HoldYourTurn", "1.0.0.0", "/workshop/content/2868840/1/HoldYourTurn.dll", false, true)],
        platformOs: "Windows",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    BugReportTriageBlock triageBlock = LoadedAssemblyClassifier.BuildReportTriageBlock(
        env, solverDeployCount: 4, solverActionCount: 12, playerActionCount: 2, recordingComplete: true);
    BugReportCombat combat = new(
        SessionId: "sess-v2-compat",
        EncounterId: "QUEEN_BOSS",
        EncounterName: "Queen",
        EncounterType: "Boss",
        CharacterId: "DEFECT",
        CharacterName: "Defect",
        Monsters: [new BugReportMonster("QUEEN", "Queen")],
        Ascension: 10,
        Act: 3,
        Floor: 48,
        ControlMode: "manual_plus_solver",
        GameMode: "Dread",
        DominionId: null,
        EngineBackend: "csharp");
    CombatBugReportClassificationSnapshot classification = new(1, 0, 2, 0, 1, []);
    BugReportHostIdentity identity = new("1.0.8", "0.114.0", "a1b2c3d", "PlayerOne", null, null);

    string reportJson = CombatBugReportDescription.SerializeReportMetadataJson(
        reportId: "0123456789abcdef0123456789abcdef",
        description: "sample note",
        combat: combat,
        classification: classification,
        identity: identity,
        worldline: null,
        triage: triageBlock,
        createdAt: DateTimeOffset.Parse("2026-12-04T03:47:12Z"));

    using JsonDocument reportDoc = JsonDocument.Parse(reportJson);
    JsonElement root = reportDoc.RootElement;
    Check(root.GetProperty("schemaVersion").GetInt32() == 2, "report.json must remain schemaVersion=2.");
    Check(root.GetProperty("bundle").GetProperty("schemaVersion").GetInt32() == 2
        && root.GetProperty("bundle").GetProperty("checkpointIndexPath").GetString() == "replay/checkpoint.json",
        "report.json bundle contract must remain backward compatible.");
    JsonElement combatEl = root.GetProperty("combat");
    Check(combatEl.GetProperty("gameMode").GetString() == "Dread"
        && combatEl.GetProperty("engineBackend").GetString() == "csharp"
        && combatEl.GetProperty("controlMode").GetString() == "manual_plus_solver",
        "report.json combat must populate gameMode and engineBackend.");
    JsonElement triageEl = root.GetProperty("triage");
    Check(triageEl.GetProperty("modelIdHash").GetUInt32() == 3918274612u
        && triageEl.GetProperty("modelHashMatchesVanilla").GetBoolean()
        && triageEl.GetProperty("vanillaContentGatePassed").GetBoolean()
        && triageEl.GetProperty("nonSystemModCount").GetInt32() == 1
        && triageEl.GetProperty("platformOs").GetString() == "Windows"
        && !triageEl.GetProperty("isMobile").GetBoolean()
        && triageEl.GetProperty("solverDeployCount").GetInt32() == 4
        && triageEl.GetProperty("solverActionCount").GetInt32() == 12
        && triageEl.GetProperty("playerActionCount").GetInt32() == 2
        && triageEl.GetProperty("recordingComplete").GetBoolean(),
        "report.json triage scalar block must expose all pre-screen fields.");
    Console.WriteLine("PASS report.json: schemaVersion=2 compatible + combat.{gameMode,engineBackend} + triage block");
}

// =========================================================================
// 6. replan-audit.txt count header formatting
// =========================================================================
{
    string header = CombatBugReportDescription.FormatReplanAuditCounts(
        searchesStarted: 3,
        continuationsReused: 1,
        routesRestored: 0,
        solverDeploysCompleted: 0,
        solverActionCount: 0,
        playerActionCount: 14,
        systemActionCount: 4,
        engineBackend: "csharp",
        replanCauseTokens: "initial_search=1 state_mismatch=0 manual_divergence=2 continuation_missing=0 deployment_drift=0 plan_exhausted=0 explicit_request=0",
        controlMode: "manual_plus_solver",
        lastSolverDeployedTurn: null);
    Check(header.Contains("deploys=0 ", StringComparison.Ordinal)
        && header.Contains("solver_actions=0 ", StringComparison.Ordinal)
        && header.Contains("player_actions=14 ", StringComparison.Ordinal)
        && header.Contains("system_actions=4 ", StringComparison.Ordinal)
        && header.Contains("engine=csharp ", StringComparison.Ordinal)
        && header.Contains("control_mode=manual_plus_solver ", StringComparison.Ordinal)
        && header.Contains("last_solver_deployed_turn=-", StringComparison.Ordinal),
        $"replan-audit header missing expected counts: {header}");
    Console.WriteLine("PASS replan-audit.txt: deploys/solver_actions/player_actions/system_actions/engine header");
}

// =========================================================================
// 7. continuation_missing auto-upload noise reduction & non-vanilla description summary
// =========================================================================
{
    CombatBugReportClassificationSnapshot pureContinuationMissing = new(
        StateMismatchReplans: 0,
        DeploymentDriftReplans: 0,
        ContinuationMissingReplans: 3,
        PlanExhaustedReplans: 0,
        ManualDivergenceReplans: 1,
        Issues: []);
    Check(!CombatBugReportDescription.ShouldRecommendAutoUpload(true, pureContinuationMissing),
        "Pure continuation_missing (ur==0 && issues==[]) must NOT trigger auto-upload banner.");

    CombatBugReportClassificationSnapshot continuationWithNonActionableIssues = new(
        StateMismatchReplans: 0,
        DeploymentDriftReplans: 0,
        ContinuationMissingReplans: 2,
        PlanExhaustedReplans: 0,
        ManualDivergenceReplans: 0,
        Issues:
        [
            new(CombatBugReportIssueKind.BetterWorldline, 1, null),
            new(CombatBugReportIssueKind.ManualHpLossIncreased, 1, null),
            new(CombatBugReportIssueKind.ManualSearchResultStale, 1, null),
            new(CombatBugReportIssueKind.FullAutoStoppedAtDeathTurn, 1, null),
        ]);
    Check(!CombatBugReportDescription.ShouldRecommendAutoUpload(true, continuationWithNonActionableIssues),
        "continuation_missing with only non-upload issues must NOT trigger anomaly banner.");

    CombatBugReportClassificationSnapshot stateMismatch = new(1, 0, 0, 0, 0, []);
    CombatBugReportClassificationSnapshot deployDrift = new(0, 1, 0, 0, 0, []);
    CombatBugReportClassificationSnapshot planExhausted = new(0, 0, 0, 1, 0, []);
    CombatBugReportClassificationSnapshot actionableIssue = new(0, 0, 0, 0, 0,
        [new(CombatBugReportIssueKind.SearchFailure, 1, "boom")]);

    Check(CombatBugReportDescription.ShouldRecommendAutoUpload(true, stateMismatch)
        && CombatBugReportDescription.ShouldRecommendAutoUpload(true, deployDrift)
        && CombatBugReportDescription.ShouldRecommendAutoUpload(true, planExhausted)
        && CombatBugReportDescription.ShouldRecommendAutoUpload(true, actionableIssue),
        "Real unexpected replans, plan exhaustion, and actionable issues must still trigger upload recommendation.");
    Check(!CombatBugReportDescription.ShouldRecommendAutoUpload(false, stateMismatch)
        && !CombatBugReportDescription.ShouldRecommendAutoUpload(false, actionableIssue),
        "Non-vanilla / suppressed upload guidance must disable automatic upload recommendation.");

    EnvironmentClassification nonVanillaEnv = LoadedAssemblyClassifier.Classify(
        [new("TrDotNetIPC_4", "1.0.0.0", "", false)],
        platformOs: "Windows",
        modelIdHash: 12345u,
        expectedVanillaModelIdHash: null,
        modelHashMatchesVanilla: false,
        vanillaContentGatePassed: true);
    string described = CombatBugReportDescription.AppendAutomaticClassification(
        "player note", stateMismatch, nonVanillaEnv);
    Check(described.Contains("运行环境：非原版/特殊环境", StringComparison.Ordinal)
        && described.Contains("模型哈希与原版不一致", StringComparison.Ordinal)
        && described.Contains("修改器/外部注入", StringComparison.Ordinal)
        && described.Contains("TrDotNetIPC_4", StringComparison.Ordinal),
        "AppendAutomaticClassification must clearly mark non-vanilla modelHash/trainer environment.");

    EnvironmentClassification cleanEnv = LoadedAssemblyClassifier.Classify(
        [new("sts2", "0.114.0.0", @"C:\game\sts2.dll", false)],
        platformOs: "Windows",
        modelIdHash: 3918274612u,
        expectedVanillaModelIdHash: 3918274612u,
        modelHashMatchesVanilla: true,
        vanillaContentGatePassed: true);
    string cleanDescribed = CombatBugReportDescription.AppendAutomaticClassification("", pureContinuationMissing, cleanEnv);
    Check(!cleanDescribed.Contains("运行环境：非原版", StringComparison.Ordinal),
        "Clean vanilla description must not emit non-vanilla warning.");
    Console.WriteLine("PASS continuation_missing noise reduction + non-vanilla environment description");
}

// =========================================================================
// 8. src/UI/English.json completeness across all modified Runtime files
// =========================================================================
{
    string englishPath = Path.Combine(repoRoot, "src", "UI", "English.json");
    Dictionary<string, string> englishMap = ParseEnglishJsonStrict(englishPath);
    string[] filesToCheck =
    [
        Path.Combine(repoRoot, "src", "Runtime", "LoadedAssemblyClassifier.cs"),
        Path.Combine(repoRoot, "src", "Runtime", "CombatBugReportDescription.cs"),
        Path.Combine(repoRoot, "src", "Runtime", "CombatBugReportUploadPolicy.cs"),
        Path.Combine(repoRoot, "src", "Runtime", "CombatBugReportMetadata.cs"),
        Path.Combine(repoRoot, "src", "Runtime", "CombatBugReportExporter.cs"),
        Path.Combine(repoRoot, "src", "Runtime", "SolverController.cs"),
    ];
    VerifyLocalizationCompleteness(englishMap, filesToCheck);
    Console.WriteLine($"PASS English.json localization completeness across {filesToCheck.Length} runtime files ({englishMap.Count} keys)");
}

// =========================================================================
// 9. P1 #4: CombatBugReportExporter search_reused compaction & non-poisoning log truncation
// =========================================================================
{
    string exporterPath = Path.Combine(repoRoot, "src", "Runtime", "CombatBugReportExporter.cs");
    string exporterSrc = File.ReadAllText(exporterPath);
    Check(exporterSrc.Contains("BuildCompactSearchResultRecord(", StringComparison.Ordinal)
        && exporterSrc.Contains("TryAppendSearchResultRecord(", StringComparison.Ordinal)
        && exporterSrc.Contains("searchResultsTruncated", StringComparison.Ordinal)
        && exporterSrc.Contains("ComputePlanHash(", StringComparison.Ordinal),
        "CombatBugReportExporter must compact search_reused records and track soft searchResultsTruncated.");
    Check(!exporterSrc.Contains("search_result_log_limit", StringComparison.Ordinal),
        "CombatBugReportExporter must no longer register fatal search_result_log_limit background failures that poison recording.complete.");
    Console.WriteLine("PASS CombatBugReportExporter: search_reused compaction & soft 8 MiB truncation invariants");
}

// =========================================================================
// 10. bundle_triage.py CLI fixes: Dread combatRules.gameMode, Rust regex, fast-path playerNote,
//     SharpGen/SmartFormat/Vortice system filter, and Player Notes report section
// =========================================================================
{
    string triageScript = Path.Combine(repoRoot, "tools", "search", "bundle_triage.py");
    Check(File.Exists(triageScript), $"Missing bundle_triage.py at {triageScript}");

    string tempRoot = Path.Combine(Path.GetTempPath(), $"combatsolver-triage-check-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempRoot);
    try
    {
        string bundlesDir = Path.Combine(tempRoot, "bundles");
        Directory.CreateDirectory(bundlesDir);

        // Bundle A: Legacy 1.0.8 Dread + Rust->C# fallback + SharpGen/SmartFormat/Vortice + playerDescription
        string zipA = Path.Combine(bundlesDir, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.zip");
        CreateSyntheticZip(zipA, new Dictionary<string, string>
        {
            ["report.json"] = """
            {
              "reportId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "createdAt": "2026-12-04T00:00:00Z",
              "modVersion": "1.0.8",
              "gameVersion": "v0.114.0",
              "submitterName": "TesterA",
              "playerDescription": "一回合过牌起防省血",
              "combat": { "sessionId": "sess-a", "characterId": "REGENT", "encounterId": "OWL_MAGISTRATE_NORMAL", "encounterType": "Monster", "ascension": 10 },
              "classification": { "issues": [] }
            }
            """,
            ["diagnostics/combat-state.json"] = """
            { "combatRules": { "gameMode": "Dread", "ascensionLevel": 10 } }
            """,
            ["diagnostics/environment.json"] = """
            {
              "os": "Microsoft Windows NT 10.0.26100.0",
              "loadedAssemblies": [
                { "name": "sts2" },
                { "name": "CombatSolver" },
                { "name": "STS2-RitsuLib" },
                { "name": "SharpGen.Runtime" },
                { "name": "SharpGen.Runtime.COM" },
                { "name": "SmartFormat" },
                { "name": "SmartFormat.ZString" },
                { "name": "Vortice.DXGI" },
                { "name": "Vortice.DirectX" },
                { "name": "Vortice.Mathematics" }
              ]
            }
            """,
            ["diagnostics/logs/combat/000.jsonl"] =
                "{\"time\":1,\"level\":\"Info\",\"message\":\"[CombatSolver/Test] RUST_KERNEL_INCOMBAT_SUCCEEDED turn=1\"}\n" +
                "{\"time\":2,\"level\":\"Info\",\"message\":\"[CombatSolver/Test] RUST_KERNEL_INCOMBAT_FALLBACK turn=3 reason=excluded\"}\n",
            ["replay/checkpoint.json"] = """
            { "sessionId": "sess-a", "recording": { "complete": true, "eventCount": 10, "originPath": "replay/current/recording/origin.json" } }
            """,
            ["replay/current/recording/origin.json"] = """
            { "modelIdHash": 3397020519, "gameVersion": "v0.114.0" }
            """,
        });

        // Bundle B: Legacy 1.0.8 Rust-only (SUCCEEDED without FALLBACK)
        string zipB = Path.Combine(bundlesDir, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.zip");
        CreateSyntheticZip(zipB, new Dictionary<string, string>
        {
            ["report.json"] = """
            {
              "reportId": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
              "createdAt": "2026-12-04T00:01:00Z",
              "modVersion": "1.0.8",
              "gameVersion": "v0.114.0",
              "submitterName": "TesterB",
              "playerDescription": "",
              "combat": { "sessionId": "sess-b", "characterId": "IRONCLAD", "encounterId": "SOUL_NEXUS_ELITE" },
              "classification": { "issues": [] }
            }
            """,
            ["diagnostics/combat-state.json"] = """{ "combatRules": { "gameMode": "Dread" } }""",
            ["diagnostics/logs/combat/000.jsonl"] =
                "{\"time\":1,\"level\":\"Info\",\"message\":\"[CombatSolver/Test] RUST_KERNEL_INCOMBAT_SUCCEEDED turn=1\"}\n",
            ["replay/checkpoint.json"] = """
            { "sessionId": "sess-b", "recording": { "complete": true, "eventCount": 5, "originPath": "replay/current/recording/origin.json" } }
            """,
            ["replay/current/recording/origin.json"] = """{ "modelIdHash": 3397020519 }""",
        });

        // Bundle C: v2 triage-summary.json fast path must preserve playerNote from report.json
        string zipC = Path.Combine(bundlesDir, "cccccccccccccccccccccccccccccccc.zip");
        CreateSyntheticZip(zipC, new Dictionary<string, string>
        {
            ["triage-summary.json"] = """
            {
              "schemaVersion": 1,
              "reportId": "cccccccccccccccccccccccccccccccc",
              "createdAt": "2026-12-04T00:02:00Z",
              "modVersion": "1.0.9",
              "gameVersion": "v0.114.0",
              "sessionId": "sess-c",
              "combat": { "characterId": "DEFECT", "encounterId": "QUEEN_BOSS", "gameMode": "Dread" },
              "environment": { "modelIdHash": 3397020519, "modelHashMatchesVanilla": true, "thirdPartyMods": [], "suspiciousEnvFlags": [] },
              "execution": { "engineBackend": "csharp", "hasSolverDeploy": true, "eventCount": 12 },
              "signals": { "unexpectedReplans": 0, "issueKinds": [], "playerHasNote": true }
            }
            """,
            ["report.json"] = """
            {
              "reportId": "cccccccccccccccccccccccccccccccc",
              "submitterName": "TesterC",
              "playerDescription": "快路径备注不能丢失"
            }
            """,
        });

        string inspectOut = Path.Combine(tempRoot, "triage_inspect.json");
        string reportOut = Path.Combine(tempRoot, "triage_report.md");

        RunPython(repoRoot, [triageScript, "inspect", "--dir", bundlesDir, "--dedup", "--out", inspectOut]);
        RunPython(repoRoot, [triageScript, "report", "--dir", tempRoot, "--inspect-json", inspectOut, "--out", reportOut]);

        using JsonDocument inspDoc = JsonDocument.Parse(File.ReadAllText(inspectOut));
        Dictionary<string, JsonElement> byId = inspDoc.RootElement.GetProperty("bundles")
            .EnumerateArray()
            .ToDictionary(static el => el.GetProperty("reportId").GetString()!, StringComparer.Ordinal);

        JsonElement recA = byId["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"];
        Check(recA.GetProperty("combat").GetProperty("gameMode").GetString() == "Dread",
            "Bundle A must detect Dread from diagnostics/combat-state.json combatRules.gameMode.");
        Check(recA.GetProperty("execution").GetProperty("engineBackend").GetString() == "rust_fallback",
            "Bundle A with SUCCEEDED + FALLBACK must classify engineBackend=rust_fallback.");
        Check(recA.GetProperty("environment").GetProperty("thirdPartyMods").GetArrayLength() == 0,
            "Bundle A with SharpGen/SmartFormat/Vortice must report 0 thirdPartyMods.");
        Check(recA.GetProperty("playerNote").GetString() == "一回合过牌起防省血",
            "Bundle A must extract playerNote.");

        JsonElement recB = byId["bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"];
        Check(recB.GetProperty("execution").GetProperty("engineBackend").GetString() == "rust",
            "Bundle B with only RUST_KERNEL_INCOMBAT_SUCCEEDED must classify engineBackend=rust.");

        JsonElement recC = byId["cccccccccccccccccccccccccccccccc"];
        Check(recC.GetProperty("source").GetString() == "triage-summary.json",
            "Bundle C must take the triage-summary.json fast path.");
        Check(recC.GetProperty("playerNote").GetString() == "快路径备注不能丢失",
            "Bundle C fast path must preserve playerNote from report.json instead of hardcoding empty string.");

        string reportMd = File.ReadAllText(reportOut);
        Check(reportMd.Contains("## Player Notes (2)", StringComparison.Ordinal)
            && reportMd.Contains("一回合过牌起防省血", StringComparison.Ordinal)
            && reportMd.Contains("快路径备注不能丢失", StringComparison.Ordinal),
            "bundle_triage.py report must emit dedicated Player Notes section with both notes.");
        Console.WriteLine("PASS bundle_triage.py: Dread combatRules, Rust/fallback regex, fast-path playerNote, system DLL filter, Player Notes section");
    }
    finally
    {
        try { Directory.Delete(tempRoot, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }
}

Console.WriteLine("BUNDLE_SCHEMA_V2_CHECKS_OK");
return 0;

static void CreateSyntheticZip(string path, IReadOnlyDictionary<string, string> entries)
{
    using FileStream fs = File.Create(path);
    using ZipArchive archive = new(fs, ZipArchiveMode.Create);
    foreach ((string name, string content) in entries)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

static void RunPython(string workingDir, IReadOnlyList<string> args)
{
    string py = OperatingSystem.IsWindows() ? "python" : "python3";
    ProcessStartInfo psi = new(py)
    {
        WorkingDirectory = workingDir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (string arg in args)
        psi.ArgumentList.Add(arg);
    using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {py}");
    string stdout = proc.StandardOutput.ReadToEnd();
    string stderr = proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    Check(proc.ExitCode == 0, $"Python exited with {proc.ExitCode}: {stdout}\n{stderr}");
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

static Dictionary<string, string> ParseEnglishJsonStrict(string path)
{
    string raw = File.ReadAllText(path);
    Dictionary<string, string> result = new(StringComparer.Ordinal);
    using JsonDocument doc = JsonDocument.Parse(raw, new JsonDocumentOptions
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    });
    Check(doc.RootElement.ValueKind == JsonValueKind.Object, "English.json root must be a JSON object.");
    foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
    {
        Check(prop.Value.ValueKind == JsonValueKind.String, $"English.json key '{prop.Name}' must have a string value.");
        string val = prop.Value.GetString()!;
        Check(!string.IsNullOrWhiteSpace(val), $"English.json key '{prop.Name}' must not be empty.");
        result[prop.Name] = val;
    }
    return result;
}

static void VerifyLocalizationCompleteness(Dictionary<string, string> englishMap, string[] files)
{
    Regex getRegex = new(@"SolverText\.Get\(\s*""((?:\\.|[^""\\])*)""\s*\)", RegexOptions.Compiled);
    Regex formatRegex = new(@"SolverText\.Format\(\s*\$""((?:\\.|[^""\\])*)""\s*\)", RegexOptions.Compiled);

    foreach (string file in files)
    {
        string text = File.ReadAllText(file);
        string fileName = Path.GetFileName(file);
        foreach (Match match in getRegex.Matches(text))
        {
            string key = JsonSerializer.Deserialize<string>("\"" + match.Groups[1].Value + "\"")!;
            Check(englishMap.ContainsKey(key), $"Missing English.json key for SolverText.Get in {fileName}: '{key}'.");
        }
        foreach (Match match in formatRegex.Matches(text))
        {
            string rawTemplate = JsonSerializer.Deserialize<string>("\"" + match.Groups[1].Value + "\"")!;
            string normalizedTemplate = NormalizeInterpolatedTemplate(rawTemplate, out string[] expectedPlaceholders);
            Check(englishMap.TryGetValue(normalizedTemplate, out string? translated),
                $"Missing English.json key for SolverText.Format in {fileName}: '{normalizedTemplate}'.");
            foreach (string placeholder in expectedPlaceholders)
            {
                Check(translated!.Contains(placeholder, StringComparison.Ordinal),
                    $"English.json translation for '{normalizedTemplate}' in {fileName} is missing placeholder '{placeholder}': '{translated}'.");
            }
        }
    }
}

static string NormalizeInterpolatedTemplate(string raw, out string[] placeholders)
{
    List<string> found = [];
    StringBuilder sb = new(raw.Length);
    int argIndex = 0;
    int i = 0;
    while (i < raw.Length)
    {
        char ch = raw[i];
        if (ch == '{')
        {
            if (i + 1 < raw.Length && raw[i + 1] == '{')
            {
                sb.Append("{{");
                i += 2;
                continue;
            }
            int depth = 1;
            int j = i + 1;
            int formatColon = -1;
            int parenDepth = 0;
            bool inString = false;
            while (j < raw.Length && depth > 0)
            {
                char c = raw[j];
                if (c == '"' && raw[j - 1] != '\\')
                    inString = !inString;
                else if (!inString)
                {
                    if (c == '(') parenDepth++;
                    else if (c == ')') parenDepth--;
                    else if (c == '{') depth++;
                    else if (c == '}') depth--;
                    else if (c == ':' && depth == 1 && parenDepth == 0 && formatColon < 0)
                        formatColon = j;
                }
                j++;
            }
            string formatSuffix = formatColon >= 0 ? raw[formatColon..(j - 1)] : string.Empty;
            string token = "{" + argIndex + formatSuffix + "}";
            argIndex++;
            found.Add(token);
            sb.Append(token);
            i = j;
        }
        else
        {
            sb.Append(ch);
            i++;
        }
    }
    placeholders = found.ToArray();
    return sb.ToString();
}
