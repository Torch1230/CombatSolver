using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CombatSolver;

internal sealed record LoadedAssemblyDescriptor(
    string Name,
    string? Version,
    string? Location,
    bool IsDynamic,
    bool? AffectsGameplay = null);

internal sealed record InstalledModSummary(
    string Name,
    string? Version,
    string Source,
    bool IsKnownFramework);

internal sealed record LoadedAssemblySummary(
    string Name,
    string? Version);

internal sealed record EnvironmentClassification(
    string PlatformOs,
    string OsDescription,
    string ProcessArchitecture,
    bool IsMobile,
    uint? ModelIdHash,
    uint? ExpectedVanillaModelIdHash,
    bool? ModelHashMatchesVanilla,
    bool VanillaContentGatePassed,
    InstalledModSummary[] InstalledMods,
    LoadedAssemblySummary[] NonSystemThirdPartyAssemblies,
    string[] SuspiciousAssemblies,
    string[] ThirdPartyMods,
    string[] SuspiciousEnvFlags,
    int NonSystemModCount,
    int FilteredSystemAssemblyCount,
    int FilteredDynamicPatchAssemblyCount,
    LoadedAssemblySummary[] FilteredLoadedAssemblies,
    LoadedAssemblySummary[] FilteredSystemAssemblies)
{
    public bool HasNonVanillaOrSuspiciousEnvironment
        => !VanillaContentGatePassed
           || ModelHashMatchesVanilla == false
           || SuspiciousEnvFlags.Length > 0;
}

internal sealed record BugReportTriageBlock(
    uint? ModelIdHash,
    bool? ModelHashMatchesVanilla,
    bool VanillaContentGatePassed,
    int NonSystemModCount,
    string[] ThirdPartyMods,
    string[] SuspiciousEnvFlags,
    string PlatformOs,
    bool IsMobile,
    int SolverDeployCount,
    int SolverActionCount,
    int PlayerActionCount,
    bool? RecordingComplete);

internal sealed record TriageFirstError(
    long? TimeUtcMs,
    string? Level,
    string? ExceptionType,
    string? Message,
    string? CheckpointId);

internal sealed record TriageSummaryInput(
    string ReportId,
    DateTimeOffset CreatedAt,
    string ModVersion,
    string? GameVersion,
    string? GameCommit,
    string? SessionId,
    string? CharacterId,
    string? EncounterId,
    string? EncounterType,
    string? GameMode,
    int? Ascension,
    int? Act,
    int? Floor,
    string? Seed,
    string ControlMode,
    EnvironmentClassification Environment,
    string? EngineBackend,
    int SearchesStarted,
    int ContinuationsReused,
    int RoutesRestored,
    int SolverDeployCount,
    int? LastSolverDeployedTurn,
    int PlayerActionCount,
    int SolverActionCount,
    int SystemActionCount,
    bool? RecordingComplete,
    string? RecordingIncompleteReason,
    string? DefaultCheckpointId,
    int StateMismatchReplans,
    int DeploymentDriftReplans,
    int ContinuationMissingReplans,
    int PlanExhaustedReplans,
    int ManualDivergenceReplans,
    string[] IssueKinds,
    string? PrimaryIssueSummary,
    string? WorldlineVerdict,
    long? WorldlineDeltaCenti,
    TriageFirstError? FirstError,
    bool PlayerHasNote);

internal static class LoadedAssemblyClassifier
{
    public const string FlagModelHashMismatch = "model_hash_mismatch";
    public const string FlagThirdPartyContent = "third_party_content";
    public const string FlagTrainerIpc = "trainer_ipc";
    public const string FlagMobilePort = "mobile_port";
    public const string FlagTimelineOrTurnHookMod = "timeline_or_turn_hook_mod";
    public const int MaxTriageSummaryBytes = 4096;
    private const int MaxReportTriageThirdPartyMods = 64;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly HashSet<string> SystemExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "mscorlib",
        "netstandard",
        "WindowsBase",
        "sts2",
        "CombatSolver",
        "0Harmony",
        "HarmonySharedState",
        "Newtonsoft.Json",
        "JetBrains.Annotations",
        "GodotSharp",
        "GodotSharpEditor",
        "GodotPlugins",
        "Sentry",
        "SmartFormat",
        "Steamworks",
        "Steamworks.NET",
    };

    private static readonly string[] SystemPrefixes =
    [
        "System.",
        "Microsoft.",
        "GodotSharp.",
        "Mono.",
        "MonoMod.",
        "Steamworks.",
        "Krafs.",
        "Sentry.",
        "SharpGen.",
        "SmartFormat.",
        "Vortice.",
    ];

    private static readonly string[] DynamicPatchPrefixes =
    [
        "DMDASM.",
        "Anonymously Hosted DynamicMethods",
        "DynamicProxyGenAssembly",
        "Castle.Proxies",
    ];

    private static readonly string[] TrainerIpcTokens =
    [
        "TrDotNetIPC",
        "WeMod",
        "CheatEngine",
        "FLiNG",
    ];

    private static readonly string[] MobilePortTokens =
    [
        "STS2Mobile",
    ];

    private static readonly string[] TimelineOrTurnHookNames =
    [
        "HoldYourTurn",
        "UndoAndRestart",
        "AncientSL",
        "Rewind",
    ];

    public static EnvironmentClassification CaptureCurrentDomain(
        uint? modelIdHash,
        uint? expectedVanillaModelIdHash,
        bool? modelHashMatchesVanilla,
        bool vanillaContentGatePassed,
        Func<Assembly, bool?>? affectsGameplayResolver = null)
    {
        Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
        List<LoadedAssemblyDescriptor> descriptors = new(loaded.Length);
        foreach (Assembly assembly in loaded)
        {
            AssemblyName? assemblyName = TryGetAssemblyName(assembly);
            string name = assemblyName?.Name ?? string.Empty;
            string? version = assemblyName?.Version?.ToString();
            bool isDynamic = assembly.IsDynamic;
            string? location = isDynamic ? null : TryGetLocation(assembly);
            bool? affectsGameplay = affectsGameplayResolver?.Invoke(assembly);
            descriptors.Add(new LoadedAssemblyDescriptor(name, version, location, isDynamic, affectsGameplay));
        }

        string osDescription = RuntimeInformation.OSDescription;
        (string platformOs, bool isMobilePlatform) = DetectCurrentPlatform(osDescription);
        return Classify(
            descriptors,
            platformOs,
            osDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            isMobilePlatform,
            modelIdHash,
            expectedVanillaModelIdHash,
            modelHashMatchesVanilla,
            vanillaContentGatePassed);
    }

    public static (string PlatformOs, bool IsMobile) DetectCurrentPlatform(string? osDescription = null)
    {
        if (OperatingSystem.IsAndroid()
            || (!string.IsNullOrEmpty(osDescription)
                && osDescription.Contains("Android", StringComparison.OrdinalIgnoreCase)))
        {
            return ("Android", true);
        }
        if (OperatingSystem.IsIOS())
            return ("iOS", true);
        if (OperatingSystem.IsWindows())
            return ("Windows", false);
        if (OperatingSystem.IsMacOS())
            return ("macOS", false);
        if (OperatingSystem.IsLinux())
            return ("Linux", false);
        return ("Unknown", false);
    }

    public static EnvironmentClassification Classify(
        IReadOnlyList<LoadedAssemblyDescriptor> assemblies,
        string platformOs,
        string? osDescription = null,
        string? processArchitecture = null,
        bool isMobilePlatform = false,
        uint? modelIdHash = null,
        uint? expectedVanillaModelIdHash = null,
        bool? modelHashMatchesVanilla = null,
        bool vanillaContentGatePassed = true)
    {
        string normalizedPlatform = NormalizePlatformOs(platformOs, osDescription, isMobilePlatform, out bool isMobile);
        int dynamicCount = 0;
        int systemCount = 0;

        Dictionary<string, InstalledModSummary> installedMods = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LoadedAssemblySummary> nonSystemThirdParty = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LoadedAssemblySummary> filteredLoaded = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LoadedAssemblySummary> filteredSystem = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> suspiciousAssemblies = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> thirdPartyModNames = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> flags = new(StringComparer.Ordinal);

        foreach (LoadedAssemblyDescriptor descriptor in assemblies)
        {
            string name = descriptor.Name?.Trim() ?? string.Empty;
            if (IsDynamicPatchAssembly(name, descriptor.IsDynamic))
            {
                dynamicCount++;
                continue;
            }

            if (IsSystemOrBaseGameAssembly(name))
            {
                systemCount++;
                filteredSystem.TryAdd(name, new LoadedAssemblySummary(name, descriptor.Version));
                continue;
            }

            filteredLoaded.TryAdd(name, new LoadedAssemblySummary(name, descriptor.Version));

            string? modSource = ResolveModSource(descriptor.Location);
            bool isKnownFramework = IsKnownFrameworkAssembly(name);
            if (modSource != null || isKnownFramework)
            {
                string source = modSource ?? "runtime";
                if (!installedMods.TryGetValue(name, out InstalledModSummary? existing)
                    || (existing.Source == "runtime" && source != "runtime"))
                {
                    installedMods[name] = new InstalledModSummary(name, descriptor.Version, source, isKnownFramework);
                }

                if (isKnownFramework)
                    continue;
            }
            else
            {
                nonSystemThirdParty.TryAdd(name, new LoadedAssemblySummary(name, descriptor.Version));
            }

            thirdPartyModNames.Add(name);

            bool isTrainer = IsTrainerIpcAssembly(name);
            bool isMobileAsm = IsMobilePortAssembly(name);
            bool isTimelineHook = IsTimelineOrTurnHookAssembly(name);

            if (isTrainer)
            {
                suspiciousAssemblies.Add(name);
                flags.Add(FlagTrainerIpc);
            }
            if (isMobileAsm)
            {
                suspiciousAssemblies.Add(name);
                isMobile = true;
                flags.Add(FlagMobilePort);
            }
            if (isTimelineHook)
            {
                suspiciousAssemblies.Add(name);
                flags.Add(FlagTimelineOrTurnHookMod);
            }
            if (!isTrainer && !isMobileAsm && !isTimelineHook && descriptor.AffectsGameplay != false)
            {
                flags.Add(FlagThirdPartyContent);
            }
        }

        if (isMobile)
            flags.Add(FlagMobilePort);
        if (modelHashMatchesVanilla == false)
            flags.Add(FlagModelHashMismatch);
        if (!vanillaContentGatePassed)
            flags.Add(FlagThirdPartyContent);

        InstalledModSummary[] sortedInstalled = installedMods.Values
            .OrderBy(static item => item.Name, StringComparer.Ordinal)
            .ThenBy(static item => item.Source, StringComparer.Ordinal)
            .ToArray();
        LoadedAssemblySummary[] sortedThirdPartyAssemblies = nonSystemThirdParty.Values
            .OrderBy(static item => item.Name, StringComparer.Ordinal)
            .ToArray();
        string[] sortedSuspicious = suspiciousAssemblies
            .OrderBy(static item => item, StringComparer.Ordinal)
            .ToArray();
        string[] sortedThirdPartyNames = thirdPartyModNames
            .OrderBy(static item => item, StringComparer.Ordinal)
            .ToArray();
        string[] sortedFlags = flags
            .OrderBy(static item => item, StringComparer.Ordinal)
            .ToArray();
        LoadedAssemblySummary[] sortedFilteredLoaded = filteredLoaded.Values
            .OrderBy(static item => item.Name, StringComparer.Ordinal)
            .ToArray();
        LoadedAssemblySummary[] sortedFilteredSystem = filteredSystem.Values
            .OrderBy(static item => item.Name, StringComparer.Ordinal)
            .ToArray();

        return new EnvironmentClassification(
            PlatformOs: normalizedPlatform,
            OsDescription: osDescription ?? System.Environment.OSVersion.ToString(),
            ProcessArchitecture: processArchitecture ?? RuntimeInformation.ProcessArchitecture.ToString(),
            IsMobile: isMobile,
            ModelIdHash: modelIdHash,
            ExpectedVanillaModelIdHash: expectedVanillaModelIdHash,
            ModelHashMatchesVanilla: modelHashMatchesVanilla,
            VanillaContentGatePassed: vanillaContentGatePassed,
            InstalledMods: sortedInstalled,
            NonSystemThirdPartyAssemblies: sortedThirdPartyAssemblies,
            SuspiciousAssemblies: sortedSuspicious,
            ThirdPartyMods: sortedThirdPartyNames,
            SuspiciousEnvFlags: sortedFlags,
            NonSystemModCount: sortedThirdPartyNames.Length,
            FilteredSystemAssemblyCount: systemCount,
            FilteredDynamicPatchAssemblyCount: dynamicCount,
            FilteredLoadedAssemblies: sortedFilteredLoaded,
            FilteredSystemAssemblies: sortedFilteredSystem);
    }

    public static bool IsDynamicPatchAssembly(string name, bool isDynamic)
    {
        if (isDynamic || string.IsNullOrWhiteSpace(name))
            return true;
        foreach (string prefix in DynamicPatchPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsSystemOrBaseGameAssembly(string name)
    {
        if (SystemExactNames.Contains(name))
            return true;
        foreach (string prefix in SystemPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsKnownFrameworkAssembly(string name)
        => MatchesModuleFamily(name, "STS2-RitsuLib")
           || MatchesModuleFamily(name, "BaseLib")
           || string.Equals(name, "BaseLibCompatibilityHelper", StringComparison.OrdinalIgnoreCase);

    public static bool IsTrainerIpcAssembly(string name)
        => ContainsAnyToken(name, TrainerIpcTokens);

    public static bool IsMobilePortAssembly(string name)
        => ContainsAnyToken(name, MobilePortTokens);

    public static bool IsTimelineOrTurnHookAssembly(string name)
    {
        foreach (string candidate in TimelineOrTurnHookNames)
        {
            if (MatchesModuleFamily(name, candidate))
                return true;
        }
        return false;
    }

    public static BugReportTriageBlock BuildReportTriageBlock(
        EnvironmentClassification environment,
        int solverDeployCount,
        int solverActionCount,
        int playerActionCount,
        bool? recordingComplete)
        => new(
            ModelIdHash: environment.ModelIdHash,
            ModelHashMatchesVanilla: environment.ModelHashMatchesVanilla,
            VanillaContentGatePassed: environment.VanillaContentGatePassed,
            NonSystemModCount: environment.NonSystemModCount,
            ThirdPartyMods: environment.ThirdPartyMods.Length <= MaxReportTriageThirdPartyMods
                ? environment.ThirdPartyMods
                : environment.ThirdPartyMods[..MaxReportTriageThirdPartyMods],
            SuspiciousEnvFlags: environment.SuspiciousEnvFlags,
            PlatformOs: environment.PlatformOs,
            IsMobile: environment.IsMobile,
            SolverDeployCount: solverDeployCount,
            SolverActionCount: solverActionCount,
            PlayerActionCount: playerActionCount,
            RecordingComplete: recordingComplete);

    public static string SerializeEnvironmentV3Json(
        EnvironmentClassification environment,
        DateTimeOffset capturedAt,
        string? modVersion,
        string? gameExecutable,
        string? userDataDirectory,
        string osVersion,
        string framework,
        bool includeDetailedSystemAssemblies)
        => JsonSerializer.Serialize(new
        {
            schemaVersion = 3,
            capturedAt,
            modVersion,
            gameExecutable,
            userDataDirectory,
            os = osVersion,
            platformOs = environment.PlatformOs,
            isMobile = environment.IsMobile,
            processArchitecture = environment.ProcessArchitecture,
            framework,
            modelIdHash = environment.ModelIdHash,
            expectedVanillaModelIdHash = environment.ExpectedVanillaModelIdHash,
            modelHashMatchesVanilla = environment.ModelHashMatchesVanilla,
            vanillaContentGatePassed = environment.VanillaContentGatePassed,
            nonSystemModCount = environment.NonSystemModCount,
            thirdPartyMods = environment.ThirdPartyMods,
            installedMods = environment.InstalledMods,
            nonSystemThirdPartyAssemblies = environment.NonSystemThirdPartyAssemblies,
            suspiciousAssemblies = environment.SuspiciousAssemblies,
            suspiciousEnvFlags = environment.SuspiciousEnvFlags,
            filteredDynamicPatchAssemblyCount = environment.FilteredDynamicPatchAssemblyCount,
            filteredSystemAssemblyCount = environment.FilteredSystemAssemblyCount,
            loadedAssemblies = environment.FilteredLoadedAssemblies,
            loadedSystemAssemblies = includeDetailedSystemAssemblies ? environment.FilteredSystemAssemblies : null,
        }, IndentedJsonOptions);

    public static string SerializeTriageSummaryJson(TriageSummaryInput input)
    {
        int unexpectedReplans = input.StateMismatchReplans + input.DeploymentDriftReplans;
        bool hasSolverDeploy = input.SolverDeployCount > 0 || input.SolverActionCount > 0;
        bool isPureManual = !hasSolverDeploy && input.PlayerActionCount > 0;
        string? primaryFailureSummary = BuildPrimaryFailureSummary(input, unexpectedReplans);

        string indented = SerializeTriagePayload(
            input,
            unexpectedReplans,
            hasSolverDeploy,
            isPureManual,
            primaryFailureSummary,
            input.Environment.ThirdPartyMods,
            input.Environment.InstalledMods,
            input.Environment.NonSystemThirdPartyAssemblies,
            input.Environment.SuspiciousAssemblies,
            input.IssueKinds,
            input.FirstError,
            IndentedJsonOptions);
        if (Encoding.UTF8.GetByteCount(indented) <= MaxTriageSummaryBytes)
            return indented;

        string compact = SerializeTriagePayload(
            input,
            unexpectedReplans,
            hasSolverDeploy,
            isPureManual,
            primaryFailureSummary,
            input.Environment.ThirdPartyMods,
            input.Environment.InstalledMods,
            input.Environment.NonSystemThirdPartyAssemblies,
            input.Environment.SuspiciousAssemblies,
            input.IssueKinds,
            input.FirstError,
            CompactJsonOptions);
        if (Encoding.UTF8.GetByteCount(compact) <= MaxTriageSummaryBytes)
            return compact;

        int[] listCaps = [16, 8, 4, 2, 0];
        int[] textCaps = [160, 100, 64, 32, 0];
        for (int step = 0; step < listCaps.Length; step++)
        {
            int cap = listCaps[step];
            int textCap = textCaps[step];
            TriageFirstError? trimmedError = input.FirstError == null
                ? null
                : input.FirstError with { Message = TruncateText(input.FirstError.Message, textCap) };
            string bounded = SerializeTriagePayload(
                input,
                unexpectedReplans,
                hasSolverDeploy,
                isPureManual,
                TruncateText(primaryFailureSummary, textCap),
                TakeAtMost(input.Environment.ThirdPartyMods, cap),
                TakeAtMost(input.Environment.InstalledMods, cap),
                TakeAtMost(input.Environment.NonSystemThirdPartyAssemblies, cap),
                TakeAtMost(input.Environment.SuspiciousAssemblies, cap),
                TakeAtMost(input.IssueKinds, Math.Max(cap, 4)),
                trimmedError,
                CompactJsonOptions);
            if (Encoding.UTF8.GetByteCount(bounded) <= MaxTriageSummaryBytes)
                return bounded;
        }

        // Guaranteed final fallback: empty variable-length lists with preserved counts & flags.
        return SerializeTriagePayload(
            input,
            unexpectedReplans,
            hasSolverDeploy,
            isPureManual,
            null,
            [],
            [],
            [],
            [],
            [],
            null,
            CompactJsonOptions);
    }

    public static TriageFirstError? ExtractFirstErrorFromJsonLines(
        byte[] utf8JsonLines,
        string? firstErrorCheckpointId = null)
    {
        if (utf8JsonLines.Length == 0)
            return null;
        string text = Encoding.UTF8.GetString(utf8JsonLines);
        foreach (string rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;
                string? level = ReadStringPropertyIgnoreCase(root, "level");
                if (!string.Equals(level, "error", StringComparison.OrdinalIgnoreCase))
                    continue;
                long? timeMs = ReadInt64PropertyIgnoreCase(root, "time");
                string? message = ReadStringPropertyIgnoreCase(root, "message");
                return new TriageFirstError(
                    TimeUtcMs: timeMs,
                    Level: "error",
                    ExceptionType: ExtractExceptionType(message),
                    Message: TruncateText(NormalizeSingleLine(message), 240),
                    CheckpointId: firstErrorCheckpointId);
            }
            catch (JsonException)
            {
                // Ignore malformed diagnostic log lines when building best-effort summary.
            }
        }
        return null;
    }

    private static string SerializeTriagePayload(
        TriageSummaryInput input,
        int unexpectedReplans,
        bool hasSolverDeploy,
        bool isPureManual,
        string? primaryFailureSummary,
        string[] thirdPartyMods,
        InstalledModSummary[] installedMods,
        LoadedAssemblySummary[] nonSystemThirdPartyAssemblies,
        string[] suspiciousAssemblies,
        string[] issueKinds,
        TriageFirstError? firstError,
        JsonSerializerOptions options)
        => JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            reportId = input.ReportId,
            createdAt = input.CreatedAt,
            sessionId = input.SessionId,
            modVersion = input.ModVersion,
            gameVersion = input.GameVersion,
            gameCommit = input.GameCommit,
            gameMode = input.GameMode,
            engineBackend = input.EngineBackend,
            modelIdHash = input.Environment.ModelIdHash,
            expectedVanillaModelIdHash = input.Environment.ExpectedVanillaModelIdHash,
            modelHashMatchesVanilla = input.Environment.ModelHashMatchesVanilla,
            platformOs = input.Environment.PlatformOs,
            isMobile = input.Environment.IsMobile,
            nonSystemModCount = input.Environment.NonSystemModCount,
            thirdPartyMods,
            suspiciousEnvFlags = input.Environment.SuspiciousEnvFlags,
            solverDeployCount = input.SolverDeployCount,
            solverActionCount = input.SolverActionCount,
            playerActionCount = input.PlayerActionCount,
            unexpectedReplans,
            issues = issueKinds,
            primaryFailureSummary,
            worldlineDelta = input.WorldlineDeltaCenti,
            combat = new
            {
                characterId = input.CharacterId,
                encounterId = input.EncounterId,
                encounterType = input.EncounterType,
                gameMode = input.GameMode,
                ascension = input.Ascension,
                act = input.Act,
                floor = input.Floor,
                seed = input.Seed,
                controlMode = input.ControlMode,
            },
            environment = new
            {
                platformOs = input.Environment.PlatformOs,
                osDescription = input.Environment.OsDescription,
                architecture = input.Environment.ProcessArchitecture,
                isMobile = input.Environment.IsMobile,
                modelIdHash = input.Environment.ModelIdHash,
                expectedVanillaModelIdHash = input.Environment.ExpectedVanillaModelIdHash,
                modelHashMatchesVanilla = input.Environment.ModelHashMatchesVanilla,
                vanillaContentGatePassed = input.Environment.VanillaContentGatePassed,
                installedMods,
                nonSystemThirdPartyAssemblies,
                suspiciousAssemblies,
                suspiciousEnvFlags = input.Environment.SuspiciousEnvFlags,
                nonSystemModCount = input.Environment.NonSystemModCount,
                filteredSystemAssemblyCount = input.Environment.FilteredSystemAssemblyCount,
                filteredDynamicPatchAssemblyCount = input.Environment.FilteredDynamicPatchAssemblyCount,
            },
            execution = new
            {
                engineBackend = input.EngineBackend,
                searchesStarted = input.SearchesStarted,
                continuationsReused = input.ContinuationsReused,
                routesRestored = input.RoutesRestored,
                solverDeployCount = input.SolverDeployCount,
                lastSolverDeployedTurn = input.LastSolverDeployedTurn,
                eventOriginCounts = new
                {
                    player = input.PlayerActionCount,
                    solver = input.SolverActionCount,
                    system = input.SystemActionCount,
                },
                hasSolverDeploy,
                isPureManual,
                recordingComplete = input.RecordingComplete,
                recordingIncompleteReason = input.RecordingIncompleteReason,
                defaultCheckpointId = input.DefaultCheckpointId,
            },
            signals = new
            {
                unexpectedReplans,
                replanCounts = new
                {
                    stateMismatch = input.StateMismatchReplans,
                    deploymentDrift = input.DeploymentDriftReplans,
                    continuationMissing = input.ContinuationMissingReplans,
                    planExhausted = input.PlanExhaustedReplans,
                    manualDivergence = input.ManualDivergenceReplans,
                },
                issueKinds,
                primaryFailureSummary,
                worldlineVerdict = input.WorldlineVerdict,
                worldlineDeltaCenti = input.WorldlineDeltaCenti,
                firstError = firstError ?? new TriageFirstError(null, null, null, null, null),
                playerHasNote = input.PlayerHasNote,
            },
        }, options);

    private static string? BuildPrimaryFailureSummary(TriageSummaryInput input, int unexpectedReplans)
    {
        if (!string.IsNullOrWhiteSpace(input.PrimaryIssueSummary))
            return TruncateText(NormalizeSingleLine(input.PrimaryIssueSummary), 240);
        if (!string.IsNullOrWhiteSpace(input.FirstError?.Message))
            return TruncateText(NormalizeSingleLine(input.FirstError.Message), 240);
        if (unexpectedReplans > 0)
        {
            return $"unexpected_replans={unexpectedReplans} " +
                   $"(state_mismatch={input.StateMismatchReplans}, deployment_drift={input.DeploymentDriftReplans})";
        }
        if (input.PlanExhaustedReplans > 0)
            return $"plan_exhausted={input.PlanExhaustedReplans}";
        return null;
    }

    private static string NormalizePlatformOs(
        string? platformOs,
        string? osDescription,
        bool isMobilePlatform,
        out bool isMobile)
    {
        string trimmed = platformOs?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, "Android", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(osDescription)
                && osDescription.Contains("Android", StringComparison.OrdinalIgnoreCase)))
        {
            isMobile = true;
            return "Android";
        }
        if (string.Equals(trimmed, "iOS", StringComparison.OrdinalIgnoreCase))
        {
            isMobile = true;
            return "iOS";
        }
        if (string.Equals(trimmed, "Windows", StringComparison.OrdinalIgnoreCase))
        {
            isMobile = isMobilePlatform;
            return "Windows";
        }
        if (string.Equals(trimmed, "macOS", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "OSX", StringComparison.OrdinalIgnoreCase))
        {
            isMobile = isMobilePlatform;
            return "macOS";
        }
        if (string.Equals(trimmed, "Linux", StringComparison.OrdinalIgnoreCase))
        {
            isMobile = isMobilePlatform;
            return "Linux";
        }
        isMobile = isMobilePlatform;
        return string.IsNullOrEmpty(trimmed) ? "Unknown" : trimmed;
    }

    private static string? ResolveModSource(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
            return null;
        string normalized = location.Replace('\\', '/');
        if (normalized.Contains("/workshop/content/", StringComparison.OrdinalIgnoreCase))
            return "workshop";
        if (normalized.Contains("/mods/", StringComparison.OrdinalIgnoreCase))
            return "mods";
        return null;
    }

    private static bool MatchesModuleFamily(string name, string family)
    {
        if (!name.StartsWith(family, StringComparison.OrdinalIgnoreCase))
            return false;
        if (name.Length == family.Length)
            return true;
        char next = name[family.Length];
        return next is '.' or '_' or '-';
    }

    private static bool ContainsAnyToken(string name, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static T[] TakeAtMost<T>(T[] items, int max)
        => items.Length <= max ? items : max <= 0 ? [] : items[..max];

    private static string? TruncateText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || maxLength <= 0)
            return null;
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    private static string? NormalizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? ReadStringPropertyIgnoreCase(JsonElement obj, string name)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }
        return null;
    }

    private static long? ReadInt64PropertyIgnoreCase(JsonElement obj, string name)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.TryGetInt64(out long value))
            {
                return value;
            }
        }
        return null;
    }

    private static string? ExtractExceptionType(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        int exIndex = message.IndexOf("exception=", StringComparison.OrdinalIgnoreCase);
        if (exIndex >= 0)
        {
            ReadOnlySpan<char> slice = message.AsSpan(exIndex + "exception=".Length).TrimStart();
            int end = slice.IndexOfAny([':', ' ', '\r', '\n']);
            string token = (end >= 0 ? slice[..end] : slice).ToString();
            if (token.Contains("Exception", StringComparison.Ordinal))
                return token;
        }
        foreach (string part in message.Split([' ', '\t', '\r', '\n', '：', ':'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.EndsWith("Exception", StringComparison.Ordinal) && part.Length <= 128)
                return part;
        }
        return null;
    }

    private static AssemblyName? TryGetAssemblyName(Assembly assembly)
    {
        try { return assembly.GetName(); }
        catch (Exception) { return null; }
    }

    private static string? TryGetLocation(Assembly assembly)
    {
        try { return assembly.Location; }
        catch (NotSupportedException) { return null; }
    }
}
