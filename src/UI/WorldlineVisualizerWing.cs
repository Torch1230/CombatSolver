using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace CombatSolver;

/// <summary>
/// Collapsible side wing attached to SolverOverlay displaying:
/// - Upper ~68%: Worldline Loom (Direction A) — real-time branching spline loom & gilded incumbent beam
/// - Lower ~32%: Loss Curve Seismograph (Direction C) — battle HP/potion convergence step-chart
/// Strictly boundary-isolated: zero references to SolverResult, PlanAction, or ModelDb.
/// </summary>
internal sealed partial class WorldlineVisualizerWing : PanelContainer
{
    public const float PreferredWidth = 248f;
    public const float PanelGap = 6f;

    private readonly WorldlineVisualizerState _state = new();
    private readonly Label _titleLabel;
    private readonly Label _rateLabel;
    private readonly Button _closeButton;
    private readonly ColorRect _headerDivider;
    private readonly WorldlineVisualizerCanvas _canvas;

    private string _lastRateText = string.Empty;
    private double _rateRefreshAccumulator;

    public event Action? CloseRequested;

    public WorldlineVisualizerWing()
    {
        Name = "WorldlineVisualizerWing";
        MouseFilter = MouseFilterEnum.Stop;
        CustomMinimumSize = new Vector2(PreferredWidth, 220f);
        SetProcess(false);

        VBoxContainer root = new()
        {
            Name = "WingLayout",
            MouseFilter = MouseFilterEnum.Pass,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        root.AddThemeConstantOverride("separation", 6);
        AddChild(root);

        HBoxContainer header = new()
        {
            Name = "WingHeader",
            CustomMinimumSize = new Vector2(0, 24),
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        header.AddThemeConstantOverride("separation", 6);
        root.AddChild(header);

        _titleLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("世界线星图"),
            SolverUiTokens.Type.Caption,
            GetGildedTitleColor(),
            FontType.Bold);
        _titleLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(_titleLabel);

        _rateLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("待机"),
            12,
            SolverUiTokens.Palette.TextMuted,
            FontType.Bold);
        _rateLabel.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        _rateLabel.HorizontalAlignment = HorizontalAlignment.Right;
        header.AddChild(_rateLabel);

        _closeButton = SolverUiTokens.CreateButton("×", SolverButtonStyle.Secondary);
        _closeButton.Name = "CloseWorldlineWing";
        _closeButton.CustomMinimumSize = new Vector2(24, 22);
        _closeButton.AddThemeFontSizeOverride("font_size", 13);
        _closeButton.TooltipText = SolverText.Get("收起世界线星图（可从顶栏「星图」重新展开）");
        _closeButton.Pressed += () => CloseRequested?.Invoke();
        header.AddChild(_closeButton);

        _headerDivider = new ColorRect
        {
            Color = SolverUiTokens.Palette.BorderSubtle,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        root.AddChild(_headerDivider);

        _canvas = new WorldlineVisualizerCanvas(_state, OnCanvasFrameStepped)
        {
            Name = "WorldlineVisualizerCanvas",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        root.AddChild(_canvas);

        ApplyTheme();
        SolverLocaleRefresh.Bind(this, RefreshLocalizedText);
    }

    internal WorldlineVisualizerState StateForTesting => _state;
    internal bool IsAnimatingForTesting => _canvas.IsProcessing();

    public void SetWingVisible(bool visible)
    {
        if (Visible != visible)
            Visible = visible;
        SyncProcessState();
        if (visible)
        {
            UpdateRateLabel(force: true);
            _canvas.InvalidateCachedText();
            _canvas.QueueRedraw();
        }
    }

    public void BeginSearch(int startTurnNumber)
    {
        _state.BeginSearch(startTurnNumber);
        _rateRefreshAccumulator = 0d;
        UpdateRateLabel(force: true);
        _canvas.InvalidateCachedText();
        SyncProcessState();
        if (Visible)
            _canvas.QueueRedraw();
    }

    public void ObserveTelemetry(SearchVisualizerTelemetry telemetry)
    {
        _state.IngestTelemetry(telemetry);
        _canvas.InvalidateCachedText();
        UpdateRateLabel(force: telemetry.IsFinal || _state.BreakthroughCount <= 1);
        SyncProcessState();
        if (Visible)
            _canvas.QueueRedraw();
    }

    public void CompleteFromSnapshot(SolverOverlaySnapshot snapshot)
    {
        Span<int> counts = stackalloc int[WorldlineVisualizerState.MaxTurnColumns];
        int turnCount = Math.Min(WorldlineVisualizerState.MaxTurnColumns, snapshot.Turns.Count);
        for (int i = 0; i < turnCount; i++)
        {
            SolverOverlayTurnSnapshot turn = snapshot.Turns[i];
            counts[i] = turn.Actions.Count + (turn.EndTurnAction != null ? 1 : 0);
        }

        bool won = snapshot.ProjectedBattleHpLossKnown && !snapshot.OnlyDeathRoutesFound;
        bool survives = !snapshot.OnlyDeathRoutesFound;
        int effectiveTurns = Math.Max(1, snapshot.Turns.Count);
        _state.ApplyCompletedSummary(
            startTurnNumber: snapshot.StartTurnNumber,
            routeTurns: effectiveTurns,
            won: won,
            survives: survives,
            projectedHpLost: Math.Max(0, snapshot.ProjectedBattleHpLost),
            plannedPotions: Math.Max(0, snapshot.ProjectedBattlePotionCount),
            turnActionCounts: counts[..turnCount],
            elapsedSeconds: _state.ElapsedSeconds);
        _canvas.InvalidateCachedText();
        UpdateRateLabel(force: true);
        SyncProcessState();
        if (Visible)
            _canvas.QueueRedraw();
    }

    public void FreezeSearch()
    {
        _state.FreezeSearch();
        _canvas.InvalidateCachedText();
        UpdateRateLabel(force: true);
        SyncProcessState();
        if (Visible)
            _canvas.QueueRedraw();
    }

    public void ApplyTheme()
    {
        AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.Background,
            SolverUiTokens.Palette.Border,
            SolverUiTokens.Radius.Large,
            horizontalPadding: 10,
            verticalPadding: 8,
            shadow: true));
        _titleLabel.AddThemeColorOverride("font_color", GetGildedTitleColor());
        _rateLabel.AddThemeColorOverride("font_color", SolverUiTokens.Palette.TextMuted);
        _headerDivider.Color = SolverUiTokens.Palette.BorderSubtle;
        SolverUiTokens.ApplyButtonStyle(_closeButton, SolverButtonStyle.Secondary);
        _canvas.ApplyThemeAndFont();
        if (Visible)
            _canvas.QueueRedraw();
    }

    public void RefreshLocalizedText()
    {
        _titleLabel.Text = SolverText.Get("世界线星图");
        _titleLabel.ApplyLocaleFontSubstitution(FontType.Bold, "font");
        _rateLabel.ApplyLocaleFontSubstitution(FontType.Bold, "font");
        _closeButton.TooltipText = SolverText.Get("收起世界线星图（可从顶栏「星图」重新展开）");
        _closeButton.ApplyLocaleFontSubstitution(FontType.Bold, "font");
        _canvas.ApplyThemeAndFont();
        _canvas.InvalidateCachedText();
        UpdateRateLabel(force: true);
        if (Visible)
            _canvas.QueueRedraw();
    }

    private void SyncProcessState()
    {
        bool shouldRun = Visible && _state.IsActiveForProcess;
        if (_canvas.IsProcessing() != shouldRun)
            _canvas.SetProcess(shouldRun);
    }

    private void OnCanvasFrameStepped(double delta)
    {
        _rateRefreshAccumulator += delta;
        if (_rateRefreshAccumulator >= 0.12d || !_state.IsActiveForProcess)
        {
            _rateRefreshAccumulator = 0d;
            UpdateRateLabel(force: !_state.IsActiveForProcess);
        }
    }

    private void UpdateRateLabel(bool force)
    {
        string text;
        Color color;
        switch (_state.RunState)
        {
            case VisualizerRunState.Searching:
                text = FormatThroughput(_state.DisplayedNodesPerSecond);
                color = SolverUiTokens.Palette.TextSecondary;
                break;
            case VisualizerRunState.Settling:
            case VisualizerRunState.Frozen:
                text = _state.HasCandidate ? SolverText.Get("已定格") : SolverText.Get("待机");
                color = _state.BestWon ? GetGildedTitleColor() : SolverUiTokens.Palette.TextMuted;
                break;
            default:
                text = SolverText.Get("待机");
                color = SolverUiTokens.Palette.TextMuted;
                break;
        }

        if (force || !string.Equals(_lastRateText, text, StringComparison.Ordinal))
        {
            _lastRateText = text;
            _rateLabel.Text = text;
            _rateLabel.AddThemeColorOverride("font_color", color);
        }
    }

    private static string FormatThroughput(double nodesPerSecond)
    {
        if (nodesPerSecond >= 1_000_000d)
            return (nodesPerSecond / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "M/s";
        if (nodesPerSecond >= 100_000d)
            return (nodesPerSecond / 1_000d).ToString("0", CultureInfo.InvariantCulture) + "k/s";
        if (nodesPerSecond >= 1_000d)
            return (nodesPerSecond / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + "k/s";
        if (nodesPerSecond >= 1d)
            return Math.Round(nodesPerSecond).ToString("0", CultureInfo.InvariantCulture) + "/s";
        return "—";
    }

    private static Color GetGildedTitleColor()
        => SolverUiTokens.IsLightTheme
            ? Color.FromHtml("9a6a16ff")
            : Color.FromHtml("e2be74ff");

    private sealed partial class WorldlineVisualizerCanvas : Control
    {
        private static readonly string[] TurnLabels = BuildTurnLabelCache();

        private readonly WorldlineVisualizerState _state;
        private readonly Action<double> _onFrameStepped;
        private readonly Vector2[] _diamondPoints = new Vector2[4];

        private Font? _font;
        private bool _textCacheDirty = true;
        private string _cachedWinLabel = string.Empty;
        private string _cachedCurveHeading = string.Empty;
        private string _cachedCurveStatus = string.Empty;
        private Color _cachedCurveStatusColor = Colors.White;
        private string _cachedSteadyTag = string.Empty;
        private string _cachedStartHpText = string.Empty;
        private string _cachedEndHpText = string.Empty;
        private string _cachedMaxAxisText = string.Empty;
        private int _cachedStartHpValue = int.MinValue;
        private int _cachedEndHpValue = int.MinValue;
        private int _cachedMaxAxisValue = int.MinValue;

        public WorldlineVisualizerCanvas(
            WorldlineVisualizerState state,
            Action<double> onFrameStepped)
        {
            _state = state;
            _onFrameStepped = onFrameStepped;
            SetProcess(false);
            ApplyThemeAndFont();
        }

        public void ApplyThemeAndFont()
        {
            this.ApplyLocaleFontSubstitution(FontType.Bold, "font");
            _font = GetThemeFont("font") ?? ThemeDB.FallbackFont;
            _textCacheDirty = true;
        }

        public void InvalidateCachedText() => _textCacheDirty = true;

        public override void _Process(double delta)
        {
            if (!IsVisibleInTree())
            {
                SetProcess(false);
                return;
            }

            bool needsRedraw = _state.Advance((float)delta);
            _onFrameStepped(delta);
            if (needsRedraw)
                QueueRedraw();
            if (!_state.IsActiveForProcess)
                SetProcess(false);
        }

        public override void _Draw()
        {
            Vector2 size = Size;
            if (size.X < 40f || size.Y < 80f)
                return;

            Font font = _font ?? ThemeDB.FallbackFont;
            EnsureCachedText();

            bool light = SolverUiTokens.IsLightTheme;
            // Refined Spire dark-slate / antique-parchment palette (zero neon slop).
            Color backdrop = light ? Color.FromHtml("f7f8faff") : Color.FromHtml("12161cff");
            Color innerBorder = light ? Color.FromHtml("dcdde2ff") : Color.FromHtml("262d38cc");
            Color gridSlate = light ? Color.FromHtml("d2d7e088") : Color.FromHtml("2c36446b");
            Color gridLabel = light ? Color.FromHtml("6c7482ff") : Color.FromHtml("748094cc");
            Color goldPrimary = light ? Color.FromHtml("9a6a16ff") : Color.FromHtml("e2be74ff");
            Color goldBright = light ? Color.FromHtml("be8724ff") : Color.FromHtml("f4da9bff");
            Color emeraldPotion = light ? Color.FromHtml("1d7a52ff") : Color.FromHtml("58b88cff");
            Color amberSurvival = light ? Color.FromHtml("b55e14ff") : Color.FromHtml("d98f4eff");
            Color ashPruned = light ? Color.FromHtml("7a8494ff") : Color.FromHtml("6c7686ff");
            Color branchNormal = light ? Color.FromHtml("5a728bff") : Color.FromHtml("7b92a8ff");
            Color branchOpening = light ? Color.FromHtml("4b647dff") : Color.FromHtml("a8b8c8ff");
            Color dangerMuted = light ? Color.FromHtml("b8382eff") : Color.FromHtml("c85f5fff");

            float dividerY = MathF.Round(size.Y * 0.675f);
            Rect2 loomArea = new(0f, 0f, size.X, MathF.Max(60f, dividerY - 5f));
            Rect2 curveArea = new(0f, dividerY + 5f, size.X, MathF.Max(48f, size.Y - dividerY - 5f));

            // 1. Subtle recessed canvases & crisp hairline divider
            DrawRect(loomArea, backdrop, filled: true);
            DrawRect(loomArea, innerBorder, filled: false, width: 1f);
            DrawRect(curveArea, backdrop, filled: true);
            DrawRect(curveArea, innerBorder, filled: false, width: 1f);
            DrawLine(
                new Vector2(2f, dividerY),
                new Vector2(size.X - 2f, dividerY),
                innerBorder,
                1f,
                antialiased: false);

            // 2. Upper ~68%: Worldline Loom (Direction A)
            DrawWorldlineLoom(
                loomArea,
                font,
                light,
                backdrop,
                gridSlate,
                gridLabel,
                goldPrimary,
                goldBright,
                emeraldPotion,
                amberSurvival,
                ashPruned,
                branchNormal,
                branchOpening,
                dangerMuted);

            // 3. Lower ~32%: Loss Curve Seismograph (Direction C)
            DrawLossCurve(
                curveArea,
                font,
                light,
                backdrop,
                gridSlate,
                gridLabel,
                goldPrimary,
                goldBright,
                emeraldPotion,
                amberSurvival,
                dangerMuted);
        }

        private void DrawWorldlineLoom(
            Rect2 area,
            Font font,
            bool light,
            Color backdrop,
            Color gridSlate,
            Color gridLabel,
            Color goldPrimary,
            Color goldBright,
            Color emeraldPotion,
            Color amberSurvival,
            Color ashPruned,
            Color branchNormal,
            Color branchOpening,
            Color dangerMuted)
        {
            const float padLeft = 14f;
            const float padRight = 14f;
            const float headerTop = 18f;
            const float padBottom = 10f;

            float plotLeft = area.Position.X + padLeft;
            float plotRight = area.End.X - padRight;
            float plotWidth = MathF.Max(20f, plotRight - plotLeft);
            float plotTop = area.Position.Y + headerTop;
            float plotBottom = area.End.Y - padBottom;
            float plotHeight = MathF.Max(24f, plotBottom - plotTop);

            float visCols = MathF.Max(1f, _state.VisibleColumns);
            int drawColCount = Math.Clamp((int)MathF.Ceiling(visCols), 1, WorldlineVisualizerState.MaxTurnColumns);
            float colSpan = MathF.Max(1f, visCols - 1f);

            float ColToX(float col)
            {
                if (visCols <= 1.01f)
                    return plotLeft + plotWidth * 0.5f;
                float norm = col / colSpan;
                return plotLeft + norm * plotWidth;
            }

            float NormToY(float yNorm) => plotTop + Math.Clamp(yNorm, 0.04f, 0.96f) * plotHeight;

            // Faint horizontal loom guide lines
            float midY = plotTop + plotHeight * 0.5f;
            DrawLine(new Vector2(plotLeft - 4f, midY), new Vector2(plotRight + 4f, midY),
                new Color(gridSlate.R, gridSlate.G, gridSlate.B, gridSlate.A * 0.65f), 1f, false);

            // Vertical turn columns & subtle top ticks (T1, T2, ..., Tn / 胜)
            int labelStep = drawColCount > 10 ? 2 : 1;
            int winColIndex = _state.BestWon && _state.BestRouteTurns > 0
                ? Math.Clamp(_state.BestRouteTurns - 1, 0, WorldlineVisualizerState.MaxTurnColumns - 1)
                : -1;

            for (int c = 0; c < drawColCount; c++)
            {
                float x = ColToX(c);
                if (x < area.Position.X + 4f || x > area.End.X - 4f)
                    continue;

                bool isWinCol = c == winColIndex;
                bool isAnchor = _state.AnchorColumnIndex == c;
                bool isAnchoredPrefix = _state.AnchorColumnIndex > 0 && c < _state.AnchorColumnIndex;

                Color guideColor = isAnchor
                    ? new Color(goldPrimary.R, goldPrimary.G, goldPrimary.B, 0.42f)
                    : isWinCol
                        ? new Color(goldPrimary.R, goldPrimary.G, goldPrimary.B, 0.30f)
                        : gridSlate;
                DrawLine(new Vector2(x, plotTop), new Vector2(x, plotBottom), guideColor, 1f, false);

                bool drawLabel = c == 0 || c == drawColCount - 1 || isWinCol || isAnchor || (c % labelStep == 0);
                if (drawLabel)
                {
                    string colLabel = isWinCol
                        ? _cachedWinLabel
                        : GetTurnLabel(_state.StartTurnNumber + c);
                    Color lblColor = isWinCol || isAnchor
                        ? goldPrimary
                        : isAnchoredPrefix
                            ? new Color(goldPrimary.R, goldPrimary.G, goldPrimary.B, 0.72f)
                            : gridLabel;
                    DrawString(
                        font,
                        new Vector2(x - 14f, area.Position.Y + 12.5f),
                        colLabel,
                        HorizontalAlignment.Center,
                        28f,
                        10,
                        lblColor);
                }
            }

            // Layer 1: Active Branch Pulses (zero heap allocation via cubic Bezier DrawLine segments)
            float activity = _state.ActivityLevel;
            if (activity > 0.01f)
            {
                ReadOnlySpan<WorldlineBranchPulse> pulses = _state.BranchPulses;
                const int segments = 6;
                for (int i = 0; i < pulses.Length; i++)
                {
                    ref readonly WorldlineBranchPulse p = ref pulses[i];
                    if (!p.Active)
                        continue;

                    float tEnd = MathF.Min(1f, p.Progress);
                    float tStart = MathF.Max(0f, p.Progress - p.TailLength);
                    if (tEnd <= tStart + 0.004f)
                        continue;

                    Color baseCol = p.Kind switch
                    {
                        VisualizerPulseKind.Potion => emeraldPotion,
                        VisualizerPulseKind.Survival => amberSurvival,
                        VisualizerPulseKind.Opening => branchOpening,
                        VisualizerPulseKind.Endgame => goldPrimary,
                        _ => branchNormal,
                    };

                    WorldlineVisualizerState.EvaluateCubicBezier(in p, tStart, out float prevCol, out float prevY);
                    Vector2 prevPt = new(ColToX(prevCol), NormToY(prevY));

                    float span = tEnd - tStart;
                    for (int s = 1; s <= segments; s++)
                    {
                        float frac = s / (float)segments;
                        float t = tStart + span * frac;
                        WorldlineVisualizerState.EvaluateCubicBezier(in p, t, out float nextCol, out float nextY);
                        Vector2 nextPt = new(ColToX(nextCol), NormToY(nextY));

                        float segAlpha = frac * frac * p.Intensity * activity * (light ? 0.72f : 0.82f);
                        DrawLine(
                            prevPt,
                            nextPt,
                            new Color(baseCol.R, baseCol.G, baseCol.B, segAlpha),
                            p.Width * (0.55f + 0.45f * frac),
                            antialiased: true);
                        prevPt = nextPt;
                    }

                    if (p.Progress <= 1.0f)
                    {
                        float headAlpha = MathF.Min(1f, p.Intensity * activity * 1.15f);
                        DrawCircle(
                            prevPt,
                            p.Width * 1.05f,
                            new Color(baseCol.R, baseCol.G, baseCol.B, headAlpha));
                    }
                }
            }

            // Layer 2: Pruned Ash & Breakthrough Embers
            ReadOnlySpan<WorldlineEmberParticle> embers = _state.EmberParticles;
            for (int i = 0; i < embers.Length; i++)
            {
                ref readonly WorldlineEmberParticle e = ref embers[i];
                if (!e.Active)
                    continue;
                float lifeFrac = 1f - Math.Clamp(e.Age / MathF.Max(0.01f, e.Lifetime), 0f, 1f);
                float alpha = lifeFrac * lifeFrac * (e.IsGold ? 0.85f : 0.58f);
                Color ec = e.IsGold ? goldBright : ashPruned;
                DrawCircle(
                    new Vector2(ColToX(e.ColumnPos), NormToY(e.YNorm)),
                    e.Size * (0.45f + 0.55f * lifeFrac),
                    new Color(ec.R, ec.G, ec.B, alpha));
            }

            // Layer 3: Main Best-Route Gilded Trunk (or Amber Survival Probe)
            ReadOnlySpan<WorldlineTrunkNodeSpring> trunk = _state.TrunkNodes;
            if (_state.HasCandidate)
            {
                int trunkCols = Math.Clamp(_state.BestRouteTurns, 1, drawColCount);
                Color trunkMain = _state.BestWon
                    ? goldPrimary
                    : (_state.BestSurvives ? amberSurvival : dangerMuted);
                Color trunkCore = _state.BestWon
                    ? goldBright
                    : (_state.BestSurvives ? amberSurvival.Lightened(0.18f) : dangerMuted.Lightened(0.15f));
                float winBoost = _state.FirstWinFlash;

                if (trunkCols == 1)
                {
                    // Single-turn lethal: draw an elegant gilded chord from left origin to center node.
                    Vector2 origin = new(plotLeft + 6f, midY);
                    Vector2 nodePt = new(ColToX(0), NormToY(trunk[0].CurrentY));
                    DrawSplineChord(origin, nodePt, trunkMain, trunkCore, 2.3f, 0.18f + winBoost * 0.24f);
                }
                else
                {
                    for (int c = 0; c < trunkCols - 1; c++)
                    {
                        Vector2 p0 = new(ColToX(c), NormToY(trunk[c].CurrentY));
                        Vector2 p1 = new(ColToX(c + 1), NormToY(trunk[c + 1].CurrentY));
                        bool lockedPrefix = _state.AnchorColumnIndex > 0 && c < _state.AnchorColumnIndex;
                        float glow = MathF.Max(trunk[c].Glow, trunk[c + 1].Glow);
                        float width = lockedPrefix ? 2.6f : 2.1f;
                        float haloAlpha = (lockedPrefix ? 0.26f : 0.16f) + glow * 0.16f + winBoost * 0.22f;
                        DrawSplineChord(p0, p1, trunkMain, trunkCore, width, haloAlpha);
                    }
                }

                // Trunk Nodes (subtle radius scaling by real BestRouteTurnActionCounts)
                for (int c = 0; c < trunkCols; c++)
                {
                    Vector2 pt = new(ColToX(c), NormToY(trunk[c].CurrentY));
                    float weight = trunk[c].CurrentActionWeight;
                    float radius = 3.0f + 2.5f * weight;
                    bool isTerminalWin = _state.BestWon && c == trunkCols - 1;
                    bool isLocked = _state.AnchorColumnIndex > 0 && c < _state.AnchorColumnIndex;

                    if (trunk[c].Glow > 0.02f || winBoost > 0.02f || isTerminalWin)
                    {
                        float haloA = MathF.Min(0.45f, (isTerminalWin ? 0.18f : 0.08f) + trunk[c].Glow * 0.26f + winBoost * 0.24f);
                        DrawCircle(pt, radius + 3.8f, new Color(trunkCore.R, trunkCore.G, trunkCore.B, haloA));
                    }

                    DrawCircle(pt, radius, backdrop);
                    DrawArc(pt, radius, 0f, MathF.Tau, 20, isLocked ? goldBright : trunkMain, isLocked ? 2.0f : 1.6f, true);
                    DrawCircle(pt, MathF.Max(1.3f, radius * 0.42f), trunkCore);

                    if (isTerminalWin)
                    {
                        DrawArc(pt, radius + 2.8f, 0f, MathF.Tau, 24,
                            new Color(goldBright.R, goldBright.G, goldBright.B, 0.70f), 1.1f, true);
                    }
                }
            }
            else if (_state.RunState == VisualizerRunState.Searching)
            {
                // Pre-candidate amber exploration frontier beam
                int probeCol = Math.Clamp(_state.ActiveFrontierTurn - 1, 0, drawColCount - 1);
                Vector2 probePt = new(ColToX(probeCol), NormToY(trunk[probeCol].CurrentY));
                for (int c = 0; c < probeCol; c++)
                {
                    Vector2 p0 = new(ColToX(c), NormToY(trunk[c].CurrentY));
                    Vector2 p1 = new(ColToX(c + 1), NormToY(trunk[c + 1].CurrentY));
                    DrawSplineChord(
                        p0,
                        p1,
                        new Color(amberSurvival.R, amberSurvival.G, amberSurvival.B, 0.55f),
                        new Color(amberSurvival.R, amberSurvival.G, amberSurvival.B, 0.72f),
                        1.4f,
                        0.10f);
                }
                float pulse = 0.5f + 0.5f * MathF.Sin(_state.SimulationTime * 5.2f);
                DrawArc(probePt, 5.5f + pulse * 3.5f, 0f, MathF.Tau, 20,
                    new Color(amberSurvival.R, amberSurvival.G, amberSurvival.B, 0.45f + pulse * 0.35f), 1.3f, true);
                DrawCircle(probePt, 3.0f, amberSurvival);
            }
            else if (_state.RunState == VisualizerRunState.Idle)
            {
                // Quiet awaiting-search motif
                DrawString(
                    font,
                    new Vector2(area.Position.X, midY + 4f),
                    SolverText.Get("等待推演"),
                    HorizontalAlignment.Center,
                    area.Size.X,
                    11,
                    gridLabel);
            }

            // Phase-coupled overlays: RefiningEndgame dual rotating anchor ring / SeekingSurvival probe
            if (_state.RunState == VisualizerRunState.Searching)
            {
                if (_state.AnchorColumnIndex >= 0 && _state.AnchorColumnIndex < drawColCount)
                {
                    int aCol = _state.AnchorColumnIndex;
                    Vector2 anchorPt = new(ColToX(aCol), NormToY(trunk[aCol].CurrentY));
                    float angle = _state.AnchorRingAngle;
                    float pulse = 0.5f + 0.5f * MathF.Sin(_state.SimulationTime * 4.5f);
                    Color outerCol = new(goldPrimary.R, goldPrimary.G, goldPrimary.B, 0.65f + pulse * 0.25f);
                    Color innerCol = new(goldBright.R, goldBright.G, goldBright.B, 0.78f);

                    // Outer dual-arc rotating lock ring
                    DrawArc(anchorPt, 11.5f + pulse * 1.5f, angle, angle + 2.2f, 16, outerCol, 1.4f, true);
                    DrawArc(anchorPt, 11.5f + pulse * 1.5f, angle + MathF.PI, angle + MathF.PI + 2.2f, 16, outerCol, 1.4f, true);
                    // Inner counter-rotating ring
                    float innerAngle = -angle * 0.75f;
                    DrawArc(anchorPt, 7.8f, innerAngle, innerAngle + 2.5f, 14, innerCol, 1.2f, true);
                    DrawArc(anchorPt, 7.8f, innerAngle + MathF.PI, innerAngle + MathF.PI + 2.5f, 14, innerCol, 1.2f, true);
                }
                else if (!_state.BestWon && _state.HasCandidate)
                {
                    int fCol = Math.Clamp(_state.ActiveFrontierTurn - 1, 0, drawColCount - 1);
                    Vector2 fPt = new(ColToX(fCol), NormToY(trunk[fCol].CurrentY));
                    float pulse = 0.5f + 0.5f * MathF.Sin(_state.SimulationTime * 5.0f);
                    DrawArc(fPt, 6.5f + pulse * 4.0f, 0f, MathF.Tau, 20,
                        new Color(amberSurvival.R, amberSurvival.G, amberSurvival.B, 0.35f + pulse * 0.40f), 1.3f, true);
                }
            }

            // Layer 4: Breakthrough Ripples & Floating Delta Labels
            ReadOnlySpan<WorldlineRippleWave> ripples = _state.RippleWaves;
            for (int i = 0; i < ripples.Length; i++)
            {
                ref readonly WorldlineRippleWave r = ref ripples[i];
                if (!r.Active)
                    continue;
                float u = Math.Clamp(r.Age / MathF.Max(0.01f, r.Duration), 0f, 1f);
                float easeOut = 1f - (1f - u) * (1f - u) * (1f - u);
                float alpha = (1f - u) * (1f - u) * (r.IsFirstWin ? 0.88f : 0.72f);
                Vector2 center = new(ColToX(r.ColumnPos), NormToY(r.YNorm));
                DrawArc(center, 4f + easeOut * r.MaxRadius, 0f, MathF.Tau, 28,
                    new Color(goldBright.R, goldBright.G, goldBright.B, alpha),
                    r.IsFirstWin ? 1.8f : 1.4f, true);
                if (r.IsFirstWin && u < 0.85f)
                {
                    float innerEase = Math.Clamp(easeOut * 0.65f, 0f, 1f);
                    DrawArc(center, 3f + innerEase * r.MaxRadius, 0f, MathF.Tau, 24,
                        new Color(goldPrimary.R, goldPrimary.G, goldPrimary.B, alpha * 0.65f), 1.2f, true);
                }
            }

            ReadOnlySpan<WorldlineFloatingDelta> deltas = _state.FloatingDeltas;
            for (int i = 0; i < deltas.Length; i++)
            {
                ref readonly WorldlineFloatingDelta d = ref deltas[i];
                if (!d.Active)
                    continue;
                float u = Math.Clamp(d.Age / MathF.Max(0.01f, d.Duration), 0f, 1f);
                float fadeIn = Math.Clamp(u / 0.15f, 0f, 1f);
                float fadeOut = Math.Clamp((1f - u) / 0.35f, 0f, 1f);
                float alpha = fadeIn * fadeOut;
                float x = Math.Clamp(ColToX(d.ColumnPos), area.Position.X + 34f, area.End.X - 34f);
                float y = MathF.Max(area.Position.Y + 24f, NormToY(d.YNorm) - 10f - u * 22f);

                Color tagColor = d.Kind switch
                {
                    VisualizerDeltaKind.PotionSaved => emeraldPotion,
                    VisualizerDeltaKind.ZeroDamage => emeraldPotion,
                    VisualizerDeltaKind.FirstWin => goldBright,
                    _ => goldPrimary,
                };
                string label = FormatDeltaLabel(d.Kind, d.Value);
                DrawString(
                    font,
                    new Vector2(x - 36f, y),
                    label,
                    HorizontalAlignment.Center,
                    72f,
                    11,
                    new Color(tagColor.R, tagColor.G, tagColor.B, alpha));
            }
        }

        private void DrawLossCurve(
            Rect2 area,
            Font font,
            bool light,
            Color backdrop,
            Color gridSlate,
            Color gridLabel,
            Color goldPrimary,
            Color goldBright,
            Color emeraldPotion,
            Color amberSurvival,
            Color dangerMuted)
        {
            const float padLeft = 10f;
            const float padRight = 10f;
            const float headerHeight = 19f;
            const float padBottom = 10f;

            // Header row: left "战损收敛" / "Loss curve", right latest status short tag
            float headerBaselineY = area.Position.Y + 13.5f;
            DrawString(
                font,
                new Vector2(area.Position.X + padLeft, headerBaselineY),
                _cachedCurveHeading,
                HorizontalAlignment.Left,
                96f,
                11,
                SolverUiTokens.Palette.TextSecondary);

            DrawString(
                font,
                new Vector2(area.Position.X + 90f, headerBaselineY),
                _cachedCurveStatus,
                HorizontalAlignment.Right,
                MathF.Max(20f, area.Size.X - 90f - padRight),
                11,
                _cachedCurveStatusColor);

            float plotLeft = area.Position.X + padLeft + 18f;
            float plotRight = area.End.X - padRight;
            float plotTop = area.Position.Y + headerHeight + 5f;
            float plotBottom = area.End.Y - padBottom;
            float plotWidth = MathF.Max(20f, plotRight - plotLeft);
            float plotHeight = MathF.Max(18f, plotBottom - plotTop);

            // Subtle horizontal reference grid (max & 0 HP baseline)
            DrawLine(new Vector2(plotLeft, plotBottom), new Vector2(plotRight, plotBottom), gridSlate, 1f, false);
            DrawLine(new Vector2(plotLeft, plotTop), new Vector2(plotRight, plotTop),
                new Color(gridSlate.R, gridSlate.G, gridSlate.B, gridSlate.A * 0.55f), 1f, false);
            DrawString(font, new Vector2(area.Position.X + 4f, plotBottom + 3f), "0",
                HorizontalAlignment.Right, 20f, 9, gridLabel);

            ReadOnlySpan<SearchConvergencePoint> points = _state.ConvergencePoints;
            if (points.Length == 0)
            {
                float cy = plotTop + plotHeight * 0.55f;
                DrawLine(new Vector2(plotLeft, cy), new Vector2(plotRight, cy),
                    new Color(gridSlate.R, gridSlate.G, gridSlate.B, 0.5f), 1f, false);
                return;
            }

            int maxHp = 4;
            for (int i = 0; i < points.Length; i++)
            {
                if (points[i].ProjectedHpLost > maxHp)
                    maxHp = points[i].ProjectedHpLost;
            }
            // Add small breathing headroom so top dots never touch border
            int yScaleMax = maxHp <= 4 ? 5 : (int)MathF.Ceiling(maxHp * 1.15f);
            if (_cachedMaxAxisValue != yScaleMax)
            {
                _cachedMaxAxisValue = yScaleMax;
                _cachedMaxAxisText = yScaleMax.ToString(CultureInfo.InvariantCulture);
            }
            DrawString(font, new Vector2(area.Position.X + 4f, plotTop + 4f), _cachedMaxAxisText,
                HorizontalAlignment.Right, 20f, 9, gridLabel);

            double lastPtTime = points[^1].ElapsedSeconds;
            double totalTime = Math.Max(0.25d, Math.Max(_state.VisualElapsedSeconds, lastPtTime));

            float TimeToX(double t)
                => plotLeft + (float)Math.Clamp(t / totalTime, 0d, 1d) * plotWidth;

            float HpToY(int hp)
                => plotBottom - Math.Clamp(hp / (float)yScaleMax, 0f, 1f) * plotHeight;

            Color lineColor = _state.BestWon
                ? (_state.BestProjectedHpLost == 0 ? emeraldPotion : goldPrimary)
                : (_state.BestSurvives ? amberSurvival : dangerMuted);
            Color fillColor = new(lineColor.R, lineColor.G, lineColor.B, light ? 0.13f : 0.15f);

            // Step-curve translucent fill + crisp step-line (ZERO heap allocation via DrawRect + DrawLine)
            for (int i = 0; i < points.Length; i++)
            {
                float x0 = TimeToX(points[i].ElapsedSeconds);
                float y0 = HpToY(points[i].ProjectedHpLost);
                float x1 = i + 1 < points.Length
                    ? TimeToX(points[i + 1].ElapsedSeconds)
                    : plotRight;

                float segWidth = MathF.Max(0f, x1 - x0);
                float fillHeight = MathF.Max(0f, plotBottom - y0);
                if (segWidth > 0.5f && fillHeight > 0.5f)
                    DrawRect(new Rect2(x0, y0, segWidth, fillHeight), fillColor, filled: true);

                // Horizontal step segment
                if (segWidth > 0.25f)
                {
                    bool isPlateauTail = i == points.Length - 1 && _state.IsPlateauStable;
                    if (isPlateauTail)
                    {
                        // Calm steady plateau extension line
                        DrawDashedLine(
                            new Vector2(x0, y0),
                            new Vector2(x1, y0),
                            new Color(emeraldPotion.R, emeraldPotion.G, emeraldPotion.B, 0.72f),
                            1.5f,
                            dash: 4.5f,
                            aligned: true,
                            antialiased: true);
                    }
                    else
                    {
                        DrawLine(new Vector2(x0, y0), new Vector2(x1, y0), lineColor, 1.7f, antialiased: true);
                    }
                }

                // Vertical drop/step to next milestone
                if (i + 1 < points.Length)
                {
                    float yNext = HpToY(points[i + 1].ProjectedHpLost);
                    DrawLine(new Vector2(x1, y0), new Vector2(x1, yNext), lineColor, 1.6f, antialiased: true);
                }
            }

            // Milestone glowing dots + emerald potion diamonds
            for (int i = 0; i < points.Length; i++)
            {
                ref readonly SearchConvergencePoint pt = ref points[i];
                Vector2 pos = new(TimeToX(pt.ElapsedSeconds), HpToY(pt.ProjectedHpLost));
                bool isLatest = i == points.Length - 1;
                Color dotColor = pt.Won
                    ? (pt.ProjectedHpLost == 0 ? emeraldPotion : goldBright)
                    : (pt.Survives ? amberSurvival : dangerMuted);

                if (isLatest)
                    DrawCircle(pos, 5.2f, new Color(dotColor.R, dotColor.G, dotColor.B, 0.24f));
                DrawCircle(pos, isLatest ? 2.8f : 2.1f, dotColor);

                if (pt.PlannedPotions > 0)
                {
                    // Tiny crisp emerald diamond marker denoting potion usage on this line
                    Vector2 dCenter = new(pos.X, MathF.Max(plotTop + 3.5f, pos.Y - 6.5f));
                    DrawEmeraldDiamond(dCenter, 2.7f, emeraldPotion);
                }
            }

            // Minimalist numeric annotations on first & latest breakthroughs
            ref readonly SearchConvergencePoint firstPt = ref points[0];
            ref readonly SearchConvergencePoint lastPt = ref points[^1];
            if (_cachedStartHpValue != firstPt.ProjectedHpLost)
            {
                _cachedStartHpValue = firstPt.ProjectedHpLost;
                _cachedStartHpText = firstPt.ProjectedHpLost.ToString(CultureInfo.InvariantCulture);
            }
            if (_cachedEndHpValue != lastPt.ProjectedHpLost)
            {
                _cachedEndHpValue = lastPt.ProjectedHpLost;
                _cachedEndHpText = lastPt.ProjectedHpLost.ToString(CultureInfo.InvariantCulture);
            }

            float firstX = TimeToX(firstPt.ElapsedSeconds);
            float firstY = HpToY(firstPt.ProjectedHpLost);
            float lastX = TimeToX(lastPt.ElapsedSeconds);
            float lastY = HpToY(lastPt.ProjectedHpLost);

            if (points.Length > 1 && MathF.Abs(lastX - firstX) > 22f)
            {
                DrawString(
                    font,
                    new Vector2(Math.Clamp(firstX - 6f, plotLeft, plotRight - 22f), MathF.Max(plotTop + 9f, firstY - 5f)),
                    _cachedStartHpText,
                    HorizontalAlignment.Left,
                    24f,
                    9,
                    gridLabel);
            }

            float latestLabelX = Math.Clamp(lastX - 10f, plotLeft, plotRight - 24f);
            float latestLabelY = lastY < plotTop + 13f ? lastY + 11f : lastY - 5f;
            DrawString(
                font,
                new Vector2(latestLabelX, latestLabelY),
                _cachedEndHpText,
                HorizontalAlignment.Center,
                24f,
                10,
                lineColor);

            // Soft steady-state breathing dot at right edge when plateaued
            if (_state.IsPlateauStable)
            {
                float pulse = 0.55f + 0.45f * MathF.Sin(_state.SimulationTime * 3.0f);
                Vector2 endPos = new(plotRight - 2f, lastY);
                DrawCircle(endPos, 4.5f, new Color(emeraldPotion.R, emeraldPotion.G, emeraldPotion.B, 0.22f * pulse));
                DrawCircle(endPos, 2.3f, new Color(emeraldPotion.R, emeraldPotion.G, emeraldPotion.B, 0.85f));
                if (plotRight - lastX > 36f)
                {
                    DrawString(
                        font,
                        new Vector2(plotRight - 44f, MathF.Max(plotTop + 10f, lastY - 6f)),
                        _cachedSteadyTag,
                        HorizontalAlignment.Right,
                        42f,
                        9,
                        new Color(emeraldPotion.R, emeraldPotion.G, emeraldPotion.B, 0.85f));
                }
            }
        }

        private void DrawSplineChord(
            Vector2 p0,
            Vector2 p1,
            Color mainColor,
            Color coreColor,
            float width,
            float haloAlpha)
        {
            const int steps = 8;
            float dx = (p1.X - p0.X) * 0.48f;
            Vector2 c1 = new(p0.X + dx, p0.Y);
            Vector2 c2 = new(p1.X - dx, p1.Y);
            Color haloColor = new(mainColor.R, mainColor.G, mainColor.B, haloAlpha);

            Vector2 prev = p0;
            for (int s = 1; s <= steps; s++)
            {
                float t = s / (float)steps;
                float u = 1f - t;
                float u2 = u * u;
                float t2 = t * t;
                Vector2 next = (u2 * u) * p0
                    + (3f * u2 * t) * c1
                    + (3f * u * t2) * c2
                    + (t2 * t) * p1;

                DrawLine(prev, next, haloColor, width + 3.4f, antialiased: true);
                DrawLine(prev, next, coreColor, width, antialiased: true);
                prev = next;
            }
        }

        private void DrawEmeraldDiamond(Vector2 center, float halfSize, Color color)
        {
            _diamondPoints[0] = new Vector2(center.X, center.Y - halfSize);
            _diamondPoints[1] = new Vector2(center.X + halfSize, center.Y);
            _diamondPoints[2] = new Vector2(center.X, center.Y + halfSize);
            _diamondPoints[3] = new Vector2(center.X - halfSize, center.Y);
            DrawColoredPolygon(_diamondPoints, color);
        }

        private void EnsureCachedText()
        {
            if (!_textCacheDirty)
                return;
            _textCacheDirty = false;
            _cachedWinLabel = SolverText.Get("胜");
            _cachedCurveHeading = SolverText.Get("战损收敛");
            _cachedSteadyTag = SolverText.Get("已稳");

            bool light = SolverUiTokens.IsLightTheme;
            Color gold = light ? Color.FromHtml("9a6a16ff") : Color.FromHtml("e2be74ff");
            Color emerald = light ? Color.FromHtml("1d7a52ff") : Color.FromHtml("58b88cff");
            Color amber = light ? Color.FromHtml("b55e14ff") : Color.FromHtml("d98f4eff");
            Color danger = light ? Color.FromHtml("b8382eff") : Color.FromHtml("c85f5fff");

            if (!_state.HasCandidate)
            {
                _cachedCurveStatus = _state.RunState == VisualizerRunState.Searching
                    ? SolverText.Get("推演中")
                    : SolverText.Get("待机");
                _cachedCurveStatusColor = SolverUiTokens.Palette.TextMuted;
            }
            else if (_state.BestWon)
            {
                int hp = _state.BestProjectedHpLost;
                int pot = _state.BestPlannedPotions;
                if (hp == 0 && pot == 0)
                {
                    _cachedCurveStatus = SolverText.Get("无伤!");
                    _cachedCurveStatusColor = emerald;
                }
                else if (hp == 0)
                {
                    _cachedCurveStatus = SolverText.Format($"无伤 · {pot} 药");
                    _cachedCurveStatusColor = emerald;
                }
                else if (pot == 0)
                {
                    _cachedCurveStatus = SolverText.Format($"掉 {hp} 血 · 0 药");
                    _cachedCurveStatusColor = gold;
                }
                else
                {
                    _cachedCurveStatus = SolverText.Format($"掉 {hp} 血 · {pot} 药");
                    _cachedCurveStatusColor = gold;
                }
            }
            else if (_state.BestSurvives)
            {
                _cachedCurveStatus = SolverText.Get("推演中");
                _cachedCurveStatusColor = amber;
            }
            else
            {
                _cachedCurveStatus = SolverText.Get("暂未生还");
                _cachedCurveStatusColor = danger;
            }
        }

        private static string FormatDeltaLabel(VisualizerDeltaKind kind, int value)
            => kind switch
            {
                VisualizerDeltaKind.FirstWin => SolverText.Get("首胜!"),
                VisualizerDeltaKind.ZeroDamage => SolverText.Get("无伤!"),
                VisualizerDeltaKind.HpImproved => SolverText.Format($"-{value} HP"),
                VisualizerDeltaKind.PotionSaved => SolverText.Format($"省 {value} 药"),
                VisualizerDeltaKind.ShorterRoute => SolverText.Format($"-{value} 回合"),
                _ => SolverText.Get("更优"),
            };

        private static string GetTurnLabel(int turnNumber)
        {
            if ((uint)turnNumber < (uint)TurnLabels.Length)
                return TurnLabels[turnNumber];
            return "T" + turnNumber.ToString(CultureInfo.InvariantCulture);
        }

        private static string[] BuildTurnLabelCache()
        {
            string[] labels = new string[48];
            for (int i = 0; i < labels.Length; i++)
                labels[i] = "T" + i.ToString(CultureInfo.InvariantCulture);
            return labels;
        }
    }
}
