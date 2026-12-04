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
string wingPath = Path.Combine(repoRoot, "src", "UI", "WorldlineVisualizerWing.cs");
string wingStatePath = Path.Combine(repoRoot, "src", "UI", "WorldlineVisualizerState.cs");

SolverText.LoadEnglish(englishPath);

Dictionary<string, string> englishMap = ParseEnglishJsonStrict(englishPath);

// 1. Verify stubbed SearchPhaseKind matches production src/Runtime/SolverProgress.cs 1:1
VerifySearchPhaseKindEnumSync(progressPath);

// 2. Verify all 9 SearchPhaseKind values + None + RefiningEndgame(turn>0 / turn==0) in ZH & EN
VerifyAllSearchPhaseMappings(englishMap);

// 3. Verify zero missing keys in English.json across modified UI & Runtime files
VerifyLocalizationCompleteness(englishMap, [phaseTextPath, snapshotPath, overlayPath, controllerPath, wingPath]);

// 4. Verify SearchProgressGuards (routeCache isolation, BetterWorldline isolation, CanAdoptCurrentRoute under FullAuto)
VerifySearchProgressGuards();

// 5. Verify Controller & Overlay regression invariants (no FullAuto preview block, no stale labels, no fragile prefix filter)
VerifyRuntimeAndOverlayInvariants(controllerPath, overlayPath, wingPath, wingStatePath);

// 6. Verify WorldlineVisualizerState pure animation simulation, phase anchoring, convergence history, 0.6s settle & 1000-frame pool safety
VerifyWorldlineVisualizerState();

Console.WriteLine($"UI_LIVE_PROGRESS_CHECKS_OK english_keys={englishMap.Count} phases={Enum.GetValues<SearchPhaseKind>().Length} visualizer_checks=OK");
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

    // BetterWorldline guard: ONLY completed C# SearchCompletion without player input or showcase mode
    Check(SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: true, isPreliminary: false),
        "Completed C# SearchCompletion should be observed for BetterWorldline.");
    Check(!SearchProgressGuards.ShouldObserveForBetterWorldline(
            showcaseMode: false, completedCSharpSearch: true, playerInputObserved: false,
            isSearchCompletion: false, isPreliminary: false),
        "RouteAdoption MUST NOT trigger BetterWorldline comparison.");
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
    string wingPath,
    string wingStatePath)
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
    Check(controller.Contains("ShowWorldlineVisualizer", StringComparison.Ordinal)
        && controller.Contains("ToggleWorldlineVisualizer()", StringComparison.Ordinal),
        "SolverController must expose ShowWorldlineVisualizer and ToggleWorldlineVisualizer().");

    string overlay = File.ReadAllText(overlayPath);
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
    Check(!overlay.Contains("_reviewedWorldlinesSummaryPrefix", StringComparison.Ordinal)
        && overlay.Contains("RenderSearchStats()", StringComparison.Ordinal),
        "SolverOverlay must render reviewed worldlines & elapsed stats in the right-aligned second row instead of appending to _summaryText.");

    // Strict UI boundary: WorldlineVisualizerWing & WorldlineVisualizerState must never touch mutable search types;
    // WorldlineVisualizerState must stay 100% Godot-free.
    string wingCode = File.ReadAllText(wingPath);
    string stateCode = File.ReadAllText(wingStatePath);
    foreach (string forbidden in new[] { "SolverResult", "PlanAction", "PlanCardChoice", "ModelDb" })
    {
        Check(!StripCommentLines(wingCode).Contains(forbidden, StringComparison.Ordinal),
            $"WorldlineVisualizerWing.cs must not reference mutable type '{forbidden}'.");
        Check(!StripCommentLines(stateCode).Contains(forbidden, StringComparison.Ordinal),
            $"WorldlineVisualizerState.cs must not reference mutable type '{forbidden}'.");
    }
    Check(!StripCommentLines(stateCode).Contains("using Godot", StringComparison.Ordinal),
        "WorldlineVisualizerState.cs must have zero Godot dependencies.");
}

static string StripCommentLines(string source)
    => string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

static void VerifyWorldlineVisualizerState()
{
    WorldlineVisualizerState state = new();
    Check(state.RunState == VisualizerRunState.Idle && !state.IsActiveForProcess,
        "Fresh WorldlineVisualizerState must start Idle with processing disabled.");
    Check(!state.Advance(1f / 60f), "Idle state must not request redraws.");

    // 1. Begin search + throughput-driven pulse generation during SeekingSurvival
    state.BeginSearch(startTurnNumber: 2);
    Check(state.RunState == VisualizerRunState.Searching && state.IsActiveForProcess && state.StartTurnNumber == 2,
        "BeginSearch must enter Searching state at requested start turn.");

    state.IngestTelemetry(new SearchVisualizerTelemetry(
        NodesPerSecond: 48_000d,
        TotalExpandedNodes: 4_800,
        ElapsedSeconds: 0.10d,
        PhaseKind: SearchPhaseKind.SeekingSurvival,
        PhaseFocusTurn: 0,
        ActiveFrontierTurn: 3,
        BestRouteTurns: 2,
        BestRouteGeneration: 1,
        HasCandidate: true,
        BestWon: false,
        BestSurvives: true,
        BestProjectedHpLost: 14,
        BestPlannedPotions: 1,
        BestRouteActionCount: 8,
        BestRouteTurnActionCounts: [4, 4],
        StartTurnNumber: 2));

    Check(state.HasCandidate && !state.BestWon && state.BestSurvives,
        "Survival candidate telemetry must populate state accurately.");
    Check(state.ConvergenceCount == 1 && state.ConvergencePoints[0].ProjectedHpLost == 14,
        "First candidate must record initial convergence point.");

    for (int f = 0; f < 30; f++)
        Check(state.Advance(1f / 60f), "Searching state must return true during active frames.");
    Check(state.ActiveBranchPulseCount > 0 && state.ActiveBranchPulseCount <= WorldlineVisualizerState.BranchPulseCapacity,
        $"Throughput must drive active branch pulses within capacity, got {state.ActiveBranchPulseCount}.");

    bool sawSurvivalPulse = false;
    foreach (ref readonly var p in state.BranchPulses)
    {
        if (p.Active && p.Kind == VisualizerPulseKind.Survival)
        {
            sawSurvivalPulse = true;
            break;
        }
    }
    Check(sawSurvivalPulse, "SeekingSurvival phase must emit Survival-kind exploration pulses.");

    // 2. First victory triggers golden rail-jump, FirstWinFlash, golden ripple, FirstWin delta, and convergence step
    float prevY1 = state.TrunkNodes[1].TargetY;
    state.IngestTelemetry(new SearchVisualizerTelemetry(
        NodesPerSecond: 72_000d,
        TotalExpandedNodes: 25_000,
        ElapsedSeconds: 0.45d,
        PhaseKind: SearchPhaseKind.EvaluatingPotions,
        PhaseFocusTurn: 0,
        ActiveFrontierTurn: 4,
        BestRouteTurns: 4,
        BestRouteGeneration: 2,
        HasCandidate: true,
        BestWon: true,
        BestSurvives: true,
        BestProjectedHpLost: 9,
        BestPlannedPotions: 1,
        BestRouteActionCount: 18,
        BestRouteTurnActionCounts: [5, 4, 5, 4],
        StartTurnNumber: 2));

    Check(state.BestWon && state.FirstWinFlash > 0.9f && state.BreakthroughCount == 2,
        "First victory must trigger FirstWinFlash and increment BreakthroughCount.");
    Check(state.ConvergenceCount == 2 && state.ConvergencePoints[1].Won && state.ConvergencePoints[1].ProjectedHpLost == 9,
        "First victory must append a winning convergence point.");
    Check(state.TrunkNodes[1].TargetY != prevY1,
        "New BestRouteGeneration must re-weave trunk node target rails.");

    bool sawFirstWinDelta = false;
    foreach (ref readonly var d in state.FloatingDeltas)
    {
        if (d.Active && d.Kind == VisualizerDeltaKind.FirstWin)
            sawFirstWinDelta = true;
    }
    Check(sawFirstWinDelta, "First victory breakthrough must emit FloatingDeltaKind.FirstWin.");

    bool sawFirstWinRipple = false;
    foreach (ref readonly var r in state.RippleWaves)
    {
        if (r.Active && r.IsFirstWin)
            sawFirstWinRipple = true;
    }
    Check(sawFirstWinRipple, "First victory breakthrough must emit a golden FirstWin ripple.");

    // Advance during EvaluatingPotions and verify emerald potion arcs spawn
    for (int f = 0; f < 30; f++)
        state.Advance(1f / 60f);
    bool sawPotionPulse = false;
    foreach (ref readonly var p in state.BranchPulses)
    {
        if (p.Active && p.Kind == VisualizerPulseKind.Potion)
        {
            sawPotionPulse = true;
            break;
        }
    }
    Check(sawPotionPulse, "EvaluatingPotions phase must spawn emerald Potion pulses.");

    // 3. RefiningEndgame anchor binding: StartTurnNumber=2, PhaseFocusTurn=4 => AnchorColumnIndex=2 (T4), prefix T2..T3 locked!
    state.IngestTelemetry(new SearchVisualizerTelemetry(
        NodesPerSecond: 65_000d,
        TotalExpandedNodes: 60_000,
        ElapsedSeconds: 1.00d,
        PhaseKind: SearchPhaseKind.RefiningEndgame,
        PhaseFocusTurn: 4,
        ActiveFrontierTurn: 4,
        BestRouteTurns: 4,
        BestRouteGeneration: 2,
        HasCandidate: true,
        BestWon: true,
        BestSurvives: true,
        BestProjectedHpLost: 9,
        BestPlannedPotions: 1,
        BestRouteActionCount: 18,
        BestRouteTurnActionCounts: [5, 4, 5, 4],
        StartTurnNumber: 2));

    Check(state.AnchorColumnIndex == 2,
        $"RefiningEndgame with StartTurnNumber=2 and PhaseFocusTurn=4 must bind AnchorColumnIndex=2, got {state.AnchorColumnIndex}.");

    float lockedPrefixY0 = state.TrunkNodes[0].TargetY;
    float lockedPrefixY1 = state.TrunkNodes[1].TargetY;
    float suffixY2Before = state.TrunkNodes[2].TargetY;

    // Potion saved breakthrough while anchored at T4
    state.IngestTelemetry(new SearchVisualizerTelemetry(
        NodesPerSecond: 68_000d,
        TotalExpandedNodes: 90_000,
        ElapsedSeconds: 1.45d,
        PhaseKind: SearchPhaseKind.RefiningEndgame,
        PhaseFocusTurn: 4,
        ActiveFrontierTurn: 4,
        BestRouteTurns: 4,
        BestRouteGeneration: 3,
        HasCandidate: true,
        BestWon: true,
        BestSurvives: true,
        BestProjectedHpLost: 6,
        BestPlannedPotions: 0,
        BestRouteActionCount: 17,
        BestRouteTurnActionCounts: [5, 4, 4, 4],
        StartTurnNumber: 2));

    Check(state.TrunkNodes[0].TargetY == lockedPrefixY0 && state.TrunkNodes[1].TargetY == lockedPrefixY1,
        "RefiningEndgame breakthrough must keep prefix columns 0..Anchor-1 locked.");
    Check(state.TrunkNodes[2].TargetY != suffixY2Before,
        "RefiningEndgame breakthrough must re-weave suffix columns >= AnchorColumnIndex.");

    bool sawPotionSavedDelta = false;
    foreach (ref readonly var d in state.FloatingDeltas)
    {
        if (d.Active && d.Kind == VisualizerDeltaKind.PotionSaved && d.Value == 1)
            sawPotionSavedDelta = true;
    }
    Check(sawPotionSavedDelta, "Saving 1 potion must emit FloatingDeltaKind.PotionSaved(1).");

    // 4. Plateau detection after >4s quiet winning window
    Check(!state.IsPlateauStable, "Plateau indicator must be false right after a breakthrough.");
    for (int f = 0; f < 260; f++) // ~4.33s at 60fps
        state.Advance(1f / 60f);
    Check(state.IsPlateauStable, "Plateau indicator must turn true after >4s with a winning candidate and no new breakthroughs.");

    // 5. Continuous 1000-frame stress test with 90 breakthroughs (>64 convergence cap) & phase transitions
    SearchPhaseKind[] phaseCycle =
    [
        SearchPhaseKind.ExploringAltOpenings,
        SearchPhaseKind.OptimizingPotions,
        SearchPhaseKind.RefiningEndgame,
        SearchPhaseKind.WideDeepening,
    ];
    int gen = state.BestRouteGeneration;
    for (int frame = 0; frame < 1000; frame++)
    {
        if (frame % 11 == 0)
        {
            gen++;
            SearchPhaseKind phase = phaseCycle[(frame / 11) % phaseCycle.Length];
            int hp = Math.Max(0, 60 - gen / 2);
            state.IngestTelemetry(new SearchVisualizerTelemetry(
                NodesPerSecond: 120_000d + (frame % 7) * 15_000d,
                TotalExpandedNodes: 100_000L + frame * 2_000L,
                ElapsedSeconds: 6.0d + frame / 60.0d,
                PhaseKind: phase,
                PhaseFocusTurn: phase == SearchPhaseKind.RefiningEndgame ? 4 : 0,
                ActiveFrontierTurn: 3 + (frame % 5),
                BestRouteTurns: 3 + (gen % 4),
                BestRouteGeneration: gen,
                HasCandidate: true,
                BestWon: true,
                BestSurvives: true,
                BestProjectedHpLost: hp,
                BestPlannedPotions: gen % 2,
                BestRouteActionCount: 14,
                BestRouteTurnActionCounts: [4, 4, 3, 3],
                StartTurnNumber: 2));
        }

        state.Advance(1f / 60f);

        Check(state.ActiveBranchPulseCount <= WorldlineVisualizerState.BranchPulseCapacity,
            "BranchPulse pool exceeded capacity during 1000-frame stress test.");
        Check(state.ActiveEmberCount <= WorldlineVisualizerState.EmberParticleCapacity,
            "EmberParticle pool exceeded capacity during 1000-frame stress test.");
        Check(state.ActiveRippleCount <= WorldlineVisualizerState.RippleWaveCapacity,
            "RippleWave pool exceeded capacity during 1000-frame stress test.");
        Check(state.ActiveFloatingDeltaCount <= WorldlineVisualizerState.FloatingDeltaCapacity,
            "FloatingDelta pool exceeded capacity during 1000-frame stress test.");
        Check(state.ConvergenceCount <= WorldlineVisualizerState.MaxConvergencePoints,
            "ConvergencePoints buffer exceeded 64-point cap.");
        Check(!float.IsNaN(state.VisibleColumns) && !float.IsNaN(state.TrunkNodes[0].CurrentY),
            "Spring/column simulation produced NaN.");
    }
    Check(state.ConvergenceCount == WorldlineVisualizerState.MaxConvergencePoints,
        $"Expected capped 64 convergence points after >90 breakthroughs, got {state.ConvergenceCount}.");
    Check(state.ConvergencePoints[0].Generation == 1 && state.ConvergencePoints[^1].Generation == gen,
        "Convergence compaction must preserve both initial anchor point and newest breakthrough.");

    // 6. Search end => smooth 0.6s settle fadeout => Frozen idle state with zero CPU work
    state.IngestTelemetry(new SearchVisualizerTelemetry(
        NodesPerSecond: 150_000d,
        TotalExpandedNodes: 2_500_000L,
        ElapsedSeconds: 24.0d,
        PhaseKind: SearchPhaseKind.WideDeepening,
        PhaseFocusTurn: 0,
        ActiveFrontierTurn: 4,
        BestRouteTurns: 4,
        BestRouteGeneration: gen,
        HasCandidate: true,
        BestWon: true,
        BestSurvives: true,
        BestProjectedHpLost: 0,
        BestPlannedPotions: 0,
        BestRouteActionCount: 16,
        BestRouteTurnActionCounts: [4, 4, 4, 4],
        StartTurnNumber: 2,
        IsFinal: true));

    Check(state.RunState == VisualizerRunState.Settling && state.IsActiveForProcess,
        "IsFinal telemetry must enter Settling state.");

    // Halfway (~0.3s) still settling with decaying ActivityLevel
    for (int f = 0; f < 18; f++)
        Check(state.Advance(1f / 60f), "Settling frames before 0.6s must continue redrawing.");
    Check(state.RunState == VisualizerRunState.Settling && state.ActivityLevel is > 0.1f and < 0.9f,
        $"Mid-settle activity should smoothly decay, got state={state.RunState} activity={state.ActivityLevel:F3}.");

    // Finish past 0.6s
    for (int f = 0; f < 22; f++)
        state.Advance(1f / 60f);
    Check(state.RunState == VisualizerRunState.Frozen
        && !state.IsActiveForProcess
        && state.ActivityLevel == 0f
        && state.ActiveBranchPulseCount == 0
        && state.ActiveEmberCount == 0,
        $"After 0.6s settle, state must freeze cleanly into idle (state={state.RunState}, active={state.IsActiveForProcess}, pulses={state.ActiveBranchPulseCount}).");
    Check(!state.Advance(1f / 60f), "Frozen state must return false from Advance() for zero idle redraw/CPU.");

    // 7. Cached/instant completion summary directly settles and freezes cleanly
    WorldlineVisualizerState cachedState = new();
    cachedState.ApplyCompletedSummary(
        startTurnNumber: 1,
        routeTurns: 3,
        won: true,
        survives: true,
        projectedHpLost: 0,
        plannedPotions: 0,
        turnActionCounts: [4, 3, 5],
        elapsedSeconds: 0.02d);
    Check(cachedState.RunState == VisualizerRunState.Settling && cachedState.BestWon && cachedState.BestRouteTurns == 3,
        "ApplyCompletedSummary must populate cached/instant worldline and begin brief settle.");
    for (int f = 0; f < 30; f++)
        cachedState.Advance(1f / 60f);
    Check(cachedState.RunState == VisualizerRunState.Frozen && !cachedState.IsActiveForProcess,
        "Cached/instant worldline must settle into Frozen idle state.");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
