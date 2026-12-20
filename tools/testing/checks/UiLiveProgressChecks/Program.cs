using System.Text.Json;
using System.Text.RegularExpressions;
using CombatSolver;

string repoRoot = ResolveRepositoryRoot();
string englishPath = Path.Combine(repoRoot, "src", "UI", "English.json");
string progressPath = Path.Combine(repoRoot, "src", "Runtime", "SolverProgress.cs");
string controllerPath = Path.Combine(repoRoot, "src", "Runtime", "SolverController.cs");
string overlayPath = Path.Combine(repoRoot, "src", "UI", "SolverOverlay.cs");
string snapshotPath = Path.Combine(repoRoot, "src", "UI", "SolverOverlaySnapshot.cs");
string phaseTextPath = Path.Combine(repoRoot, "src", "UI", "SearchPhaseText.cs");
string worldlineBannerTextPath = Path.Combine(repoRoot, "src", "UI", "WorldlineBannerText.cs");
string worldlineTrackerPath = Path.Combine(repoRoot, "src", "Runtime", "WorldlineAnchorTracker.cs");

SolverText.LoadEnglish(englishPath);

Dictionary<string, string> englishMap = ParseEnglishJsonStrict(englishPath);

// 1. Verify stubbed SearchPhaseKind matches production src/Runtime/SolverProgress.cs 1:1
VerifySearchPhaseKindEnumSync(progressPath);

// 2. Verify all 9 SearchPhaseKind values + None + RefiningEndgame(turn>0 / turn==0) in ZH & EN
VerifyAllSearchPhaseMappings(englishMap);

// 3. Verify zero missing keys in English.json across modified UI & Runtime files
VerifyLocalizationCompleteness(englishMap, [phaseTextPath, worldlineBannerTextPath, snapshotPath, overlayPath, controllerPath]);

// 4. Verify SearchProgressGuards (routeCache isolation, BetterWorldline eligibility, CanAdoptCurrentRoute under FullAuto)
VerifySearchProgressGuards();

// 5. Verify Controller, Snapshot, Overlay & WorldlineTracker regression invariants
VerifyRuntimeAndOverlayInvariants(controllerPath, overlayPath, snapshotPath, worldlineTrackerPath, englishMap);

// 6. Verify P1 #5 stale adoption seed / preview invalidation, AutoPrePlay lethal guard & lockstep tail-choice handling
VerifyPolicyInvalidationAndAutoPrePlayInvariants(repoRoot);

Console.WriteLine($"UI_LIVE_PROGRESS_CHECKS_OK english_keys={englishMap.Count} phases={Enum.GetValues<SearchPhaseKind>().Length}");
return 0;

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

static void VerifySearchPhaseKindEnumSync(string progressPath)
{
    string source = File.ReadAllText(progressPath);
    Match enumMatch = Regex.Match(source, @"enum\s+SearchPhaseKind\s*\{(?<body>[^\}]+)\}", RegexOptions.Singleline);
    Check(enumMatch.Success, "SearchPhaseKind enum was not found in src/Runtime/SolverProgress.cs.");
    string[] declaredMembers = Regex.Matches(enumMatch.Groups["body"].Value, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*=")
        .Select(m => m.Groups[1].Value)
        .ToArray();
    string[] stubMembers = Enum.GetNames<SearchPhaseKind>();
    Check(declaredMembers.SequenceEqual(stubMembers),
        $"SearchPhaseKind mismatch between SolverProgress.cs ({string.Join(", ", declaredMembers)}) and check stub ({string.Join(", ", stubMembers)}).");
}

static void VerifyAllSearchPhaseMappings(Dictionary<string, string> englishMap)
{
    (SearchPhaseKind Kind, int FocusTurn, string ExpectedZh, string ExpectedEn)[] cases =
    [
        (SearchPhaseKind.None, 0, "后台计算中", "Searching"),
        (SearchPhaseKind.BaselineNoPotion, 0, "正在推演无药路线", "Exploring no-potion lines"),
        (SearchPhaseKind.BaselineRoute, 0, "正在推演基础路线", "Exploring opening lines"),
        (SearchPhaseKind.EvaluatingPotions, 0, "正在评估用药方案", "Evaluating potion options"),
        (SearchPhaseKind.OptimizingPotions, 0, "正在尝试节省药水", "Checking ways to save potions"),
        (SearchPhaseKind.SeekingSurvival, 0, "正在寻找获胜路线", "Searching for a winning line"),
        (SearchPhaseKind.DeepeningStrategy, 0, "正在深化多套打法", "Deepening alternative lines"),
        (SearchPhaseKind.ExploringAltOpenings, 0, "正在尝试不同开局", "Testing alternative openings"),
        (SearchPhaseKind.RefiningEndgame, 0, "正在精修局部走法", "Refining route details"),
        (SearchPhaseKind.RefiningEndgame, 4, "正在优化第 4 回合后打法", "Refining play from turn 4"),
        (SearchPhaseKind.WideDeepening, 0, "正在扩大范围深度推演", "Running wider deep search"),
    ];

    HashSet<SearchPhaseKind> covered = [];
    foreach (var testCase in cases)
    {
        covered.Add(testCase.Kind);
        string template = SearchPhaseText.SourceTemplate(testCase.Kind, testCase.FocusTurn);
        Check(englishMap.ContainsKey(template), $"English.json missing phase template '{template}' for {testCase.Kind}.");
        Check(!template.Contains("破局", StringComparison.Ordinal),
            $"Phase template for {testCase.Kind} must not use forbidden wording '破局': '{template}'.");

        SolverText.IsEnglish = false;
        string actualZh = SearchPhaseText.Format(testCase.Kind, testCase.FocusTurn);
        Check(actualZh == testCase.ExpectedZh,
            $"ZH mismatch for {testCase.Kind}(turn={testCase.FocusTurn}): expected '{testCase.ExpectedZh}', got '{actualZh}'.");

        SolverText.IsEnglish = true;
        string actualEn = SearchPhaseText.Format(testCase.Kind, testCase.FocusTurn);
        Check(actualEn == testCase.ExpectedEn,
            $"EN mismatch for {testCase.Kind}(turn={testCase.FocusTurn}): expected '{testCase.ExpectedEn}', got '{actualEn}'.");
    }

    foreach (SearchPhaseKind kind in Enum.GetValues<SearchPhaseKind>())
        Check(covered.Contains(kind), $"SearchPhaseKind.{kind} was not covered by unit test table.");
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
    System.Text.StringBuilder sb = new(raw.Length);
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

static void VerifySearchProgressGuards()
{
    // Route cache guard: ONLY SearchCompletion without StopRequested or IsPreliminary may persist
    Check(SearchProgressGuards.ShouldStoreInRouteCache(isSearchCompletion: true, stopRequested: false, isPreliminary: false),
        "SearchCompletion should be allowed to store into routeCache.");
    Check(!SearchProgressGuards.ShouldStoreInRouteCache(isSearchCompletion: false, stopRequested: false, isPreliminary: false),
        "RouteAdoption/CurrentTurnAdoption MUST NOT pollute routeCache.");
    Check(!SearchProgressGuards.ShouldStoreInRouteCache(isSearchCompletion: true, stopRequested: true, isPreliminary: false),
        "Stopped search MUST NOT pollute routeCache.");
    Check(!SearchProgressGuards.ShouldStoreInRouteCache(isSearchCompletion: true, stopRequested: false, isPreliminary: true),
        "Preliminary result MUST NOT pollute routeCache.");

    // BetterWorldline guard: completed C# SearchCompletion (including cache restore) or exact winning RouteAdoption,
    // never preliminary, unwon adoption, CurrentTurnAdoption, player-interrupted, showcase, or non-C#.
    Check(SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: true, isPreliminary: false),
        "Completed C# SearchCompletion should be observed for BetterWorldline.");
    Check(SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: false, isPreliminary: false, isRouteAdoptionWithExactVictory: true),
        "Exact winning RouteAdoption should be observed for BetterWorldline.");
    Check(!SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: false, isPreliminary: false, isRouteAdoptionWithExactVictory: false),
        "Unwon RouteAdoption / CurrentTurnAdoption MUST NOT trigger BetterWorldline comparison.");
    Check(!SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: false, isPreliminary: true, isRouteAdoptionWithExactVictory: true),
        "Preliminary result MUST NOT trigger BetterWorldline comparison even when winning.");
    Check(!SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: true,
            isSearchCompletion: true, isPreliminary: false),
        "Player-interrupted search MUST NOT trigger BetterWorldline comparison.");
    Check(!SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: true, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: true, isPreliminary: false),
        "Showcase search MUST NOT trigger BetterWorldline comparison.");

    // CanAdoptCurrentRoute: works while searching (including FullAuto) once rendered seed exists
    Check(SearchProgressGuards.CanAdoptCurrentRoute(
            hasActiveSearch: true, hasTakeoverRequest: false, canAcceptTakeover: true,
            hasRenderedAdoptionSeed: true, hasCurrentStoppedRoute: false, canTurnSetupAdopt: false),
        "CanAdoptCurrentRoute must be true when active search has rendered adoption seed.");
    Check(!SearchProgressGuards.CanAdoptCurrentRoute(
            hasActiveSearch: true, hasTakeoverRequest: false, canAcceptTakeover: true,
            hasRenderedAdoptionSeed: false, hasCurrentStoppedRoute: false, canTurnSetupAdopt: false),
        "CanAdoptCurrentRoute must be false before any rendered adoption seed exists.");
    Check(!SearchProgressGuards.CanAdoptCurrentRoute(
            hasActiveSearch: true, hasTakeoverRequest: true, canAcceptTakeover: true,
            hasRenderedAdoptionSeed: true, hasCurrentStoppedRoute: false, canTurnSetupAdopt: false),
        "CanAdoptCurrentRoute must be false once a takeover request is already active.");
    Check(SearchProgressGuards.CanAdoptCurrentRoute(
            hasActiveSearch: false, hasTakeoverRequest: false, canAcceptTakeover: false,
            hasRenderedAdoptionSeed: false, hasCurrentStoppedRoute: true, canTurnSetupAdopt: false),
        "CanAdoptCurrentRoute must remain true for a preserved stopped candidate route.");
}

static void VerifyRuntimeAndOverlayInvariants(
    string controllerPath,
    string overlayPath,
    string snapshotPath,
    string worldlineTrackerPath,
    Dictionary<string, string> englishMap)
{
    string controller = File.ReadAllText(controllerPath);
    Check(!controller.Contains("allowPreliminaryPreview", StringComparison.Ordinal),
        "SolverController must not resurrect FullAuto-blocking allowPreliminaryPreview gate.");
    Check(!controller.Contains("onPreliminaryResult", StringComparison.Ordinal),
        "SolverController must unify live previews via SolverProgress instead of one-shot onPreliminaryResult.");
    Check(controller.Contains("SearchProgressGuards.ShouldStoreInRouteCache(", StringComparison.Ordinal),
        "SolverController must guard routeCache writes with SearchProgressGuards.ShouldStoreInRouteCache.");
    Check(controller.Contains("SearchProgressGuards.ShouldObserveForBetterWorldline(", StringComparison.Ordinal),
        "SolverController must guard BetterWorldline observation with SearchProgressGuards.ShouldObserveForBetterWorldline.");
    Check(controller.Contains("SolverText.Get(\"方案就绪 · 已采用当前路线\")", StringComparison.Ordinal),
        "MarkRouteAdopted must localize its status string via SolverText.Get.");
    Check(controller.Contains("SolverOverlay.PreservePostCombatWorldlineBanner(", StringComparison.Ordinal),
        "SolverController.ResetCore must preserve post-combat BetterWorldline floating bar on combat_ended.");
    Check(Regex.IsMatch(controller, @"RecordBetterWorldline\(\)[\s\S]{0,160}SolverOverlay\.RefreshControls\(\)", RegexOptions.Singleline),
        "SolverController.RecordBetterWorldline must actively refresh SolverOverlay controls.");

    string tracker = File.ReadAllText(worldlineTrackerPath);
    Check(!tracker.Contains("result.BoundaryReason == SearchBoundaryReason.None", StringComparison.Ordinal),
        "WorldlineAnchorTracker must not reject winning routes solely due to non-None BoundaryReason.");
    Check(!tracker.Contains("result.ActionLimitTruncations == 0", StringComparison.Ordinal),
        "WorldlineAnchorTracker must not reject winning routes solely due to unrelated ActionLimitTruncations.");
    Check(tracker.Contains("WorldlineComparison.TryQualifySearch(", StringComparison.Ordinal),
        "WorldlineAnchorTracker must evaluate eligibility via WorldlineComparison.TryQualifySearch.");
    Check(tracker.Contains("[CombatSolver/Worldline] skip stage=", StringComparison.Ordinal),
        "WorldlineAnchorTracker must emit structured skip diagnostic logs.");
    Check(!Regex.IsMatch(tracker, @"if\s*\(\s*verdict\s*==\s*WorldlineVerdict\.RescueVictory\s*\)\s*\{[^}]*return;", RegexOptions.Singleline),
        "WorldlineAnchorTracker.Publish must confirm RescueVictory instead of returning early.");

    string overlay = File.ReadAllText(overlayPath);
    Check(overlay.Contains("CreateWorldlineBanner()", StringComparison.Ordinal)
        && overlay.Contains("RefreshWorldlineBanner()", StringComparison.Ordinal)
        && overlay.Contains("PreservePostCombatWorldlineBanner(", StringComparison.Ordinal),
        "SolverOverlay must render an independent in-combat golden worldline banner and post-combat floating bar.");
    Check(!Regex.IsMatch(overlay, @"RefreshFeedbackBanner\(\)[\s\S]{0,1200}else\s+if\s*\(\s*CombatBugReportExporter\.CurrentWorldline", RegexOptions.Singleline),
        "SolverOverlay.RefreshFeedbackBanner must not hide BetterWorldline behind an else-if anomaly branch.");
    Check(overlay.Contains("SearchPhaseText.Format(progress.PhaseKind, progress.PhaseFocusTurn)", StringComparison.Ordinal),
        "SolverOverlay.ShowProgress must format search phases via SearchPhaseText.Format.");
    Check(!overlay.Contains("StartsWith(\"正在搜索\"", StringComparison.Ordinal),
        "SolverOverlay.ShowProgress must not use fragile Chinese prefix filtering.");
    Check(!overlay.Contains("SolverText.Get(\"等待候选路线\")", StringComparison.Ordinal),
        "SolverOverlay.ShowProgress must not fall back to static '等待候选路线'.");
    Check(overlay.Contains("SolverOverlaySnapshot.UsedPotionOutcome(observedDamage)", StringComparison.Ordinal),
        "SolverOverlay.ShowSearching must refresh _usedPotionOutcomeLabel from live BattleDamageSnapshot.");
    Check(overlay.Contains("SolverButtonStyle.Primary", StringComparison.Ordinal),
        "SolverOverlay.RefreshControls must highlight Adopt button with Primary style when winning candidate exists.");
    Check(!overlay.Contains("_engineBackendBadge", StringComparison.Ordinal)
        && !overlay.Contains("RefreshInCombatBackendBadge", StringComparison.Ordinal),
        "SolverOverlay status card must not render the retired engine/thread HUD badge.");
    Check(overlay.Contains("_searchHeadlineLabel", StringComparison.Ordinal)
        && overlay.Contains("RenderSearchHeadline()", StringComparison.Ordinal)
        && overlay.Contains("_searchHeadlineLabel.AutowrapMode = TextServer.AutowrapMode.Off;", StringComparison.Ordinal)
        && overlay.Contains("RenderSearchElapsed()", StringComparison.Ordinal),
        "SolverOverlay must render reviewed worldlines as a non-wrapping Row 1 headline with right-aligned elapsed time.");
    Check(overlay.Contains("_searchDetailText", StringComparison.Ordinal)
        && overlay.Contains("RenderSearchDetail(", StringComparison.Ordinal),
        "SolverOverlay must render search phase and live best candidate summary in Row 2.");
    Check(overlay.Contains("_reviewText = CreateTextLabel(\n            string.Empty,\n            SolverUiTokens.Type.Body,\n            TextPrimary,", StringComparison.Ordinal)
        || overlay.Contains("_reviewText = CreateTextLabel(\r\n            string.Empty,\r\n            SolverUiTokens.Type.Body,\r\n            TextPrimary,", StringComparison.Ordinal),
        "SolverOverlay._reviewText must use high-contrast TextPrimary color in Row 2.");

    string snapshot = File.ReadAllText(snapshotPath);
    Check(snapshot.Contains("public string? StatusContextText { get; init; }", StringComparison.Ordinal)
        && snapshot.Contains("第 {startTurnNumber} 回合 · 路线已复用", StringComparison.Ordinal),
        "SolverOverlaySnapshot must separate compact turn/reuse StatusContextText from the high-contrast ReviewSummaryText.");
    Check(englishMap["已查阅 {0:N0} 条世界线（{1:N0} 条/s）"] == "Checked {0:N0} worldlines ({1:N0}/s)"
        && englishMap["已查阅 {0:N0} 条世界线"] == "Checked {0:N0} worldlines"
        && englishMap["已用 {0:F1} s"] == "{0:F1}s",
        "English.json must provide concise worldlines and elapsed readouts.");
}

static void VerifyPolicyInvalidationAndAutoPrePlayInvariants(string repoRoot)
{
    string controller = File.ReadAllText(Path.Combine(repoRoot, "src", "Runtime", "SolverController.cs"));
    Check(controller.Contains("InvalidateStaleRouteCandidatesForPolicyChange()", StringComparison.Ordinal)
        && controller.Contains("PlayerTurnSetupCoordinator.InvalidateStaleSearchPreview(cancelActiveSearch: true);", StringComparison.Ordinal)
        && controller.Contains("if (search.Cancellation.IsCancellationRequested)", StringComparison.Ordinal),
        "SolverController must immediately clear stale adoption seed / previews and cancel stale searches on policy changes.");

    string turnSetup = File.ReadAllText(Path.Combine(repoRoot, "src", "Runtime", "PlayerTurnSetupPatches.cs"));
    Check(turnSetup.Contains("public static void InvalidateStaleSearchPreview(bool cancelActiveSearch = false)", StringComparison.Ordinal)
        && turnSetup.Contains("active.SearchCancellation?.Cancel();", StringComparison.Ordinal)
        && turnSetup.Contains("active.Interaction.ResetForSearch();", StringComparison.Ordinal)
        && turnSetup.Contains("active.ManualRecalculationRequested.Task.IsCompleted", StringComparison.Ordinal),
        "PlayerTurnSetupCoordinator must cancel stale TurnSetup searches, reset preview/adoption state, and block AdoptCurrentRoute during policy recalculation.");

    string coordinator = File.ReadAllText(Path.Combine(repoRoot, "src", "HotSearch", "HotSearchCoordinator.cs"));
    Check(coordinator.Contains("HardPotionConstraintBypassedByPrePlayVictory", StringComparison.Ordinal)
        && coordinator.Contains("TrySelectPrePlayAutoVictory(", StringComparison.Ordinal)
        && coordinator.Contains("allowPrePlayVictoryBypass", StringComparison.Ordinal),
        "HotSearchCoordinator must guard TurnSetup/AutoPrePlay immediate victories against false PotionPolicyUnsatisfiedException.");

    string replayRunner = File.ReadAllText(Path.Combine(repoRoot, "tools", "search", "OfflineSearchHarness", "PlayerBeatReplayRunner.cs"));
    Check(replayRunner.Contains("IsTailChoiceTruncation(", StringComparison.Ordinal)
        && replayRunner.Contains("\"tail_choice_truncated\"", StringComparison.Ordinal),
        "PlayerBeatReplayRunner must classify clean tail-choice truncation separately from hard lockstep errors.");

    Check(controller.Contains("SetRetainCardRandomnessRules(", StringComparison.Ordinal)
        && controller.Contains("ResolveRetainCardChoicePausePlanIndex(", StringComparison.Ordinal)
        && controller.Contains("ShowFullAutoStoppedAtRetainCardChoice(", StringComparison.Ordinal)
        && controller.Contains("pauseBeforePlanIndex:", StringComparison.Ordinal)
        && controller.Contains("TryResumeRetainCardPausePlan(", StringComparison.Ordinal)
        && controller.Contains("RetainCardPauseSelectionMatchesPlan(", StringComparison.Ordinal)
        && controller.Contains("CloneForRetainCardResume(", StringComparison.Ordinal)
        && controller.Contains("HasRetainCardPauseResume", StringComparison.Ordinal),
        "SolverController must recalc on changed NeverPlay rules, pause at the retain card's planned choice, and resume the same planned route when the selected option matches.");
    string hotEngine = File.ReadAllText(Path.Combine(repoRoot, "src", "HotKernel", "Sim", "HotCombatEngine.cs"));
    Check(hotEngine.Contains("blockedCardPlayDefIds.IndexOf(handCard.CardDefId)", StringComparison.Ordinal),
        "HotKernel legal-action enumeration must omit retain-card-randomness NeverPlay card definitions.");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
