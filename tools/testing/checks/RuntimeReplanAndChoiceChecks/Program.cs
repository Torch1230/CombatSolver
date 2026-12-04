using CombatSolver;

static void Check(bool pass, string name)
{
    if (!pass)
        throw new InvalidOperationException($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
}

// =========================================================================
// 1. Bug #4: Pure manual play (deploys=0) across multiple turns (#01/#03/#16/#46)
// =========================================================================
{
    ReplanDivergenceTracker tracker = new();
    // Turn 1 search completes at input cursor 0.
    long turn1RootSeq = tracker.CurrentInputSequence;
    tracker.RecordValidatedRoute(turn1RootSeq);

    // Player manually plays Turn 1 (0 deploys).
    tracker.ObserveInput("player");
    tracker.ObserveInput("player");
    tracker.ObserveInput("player"); // EndTurn

    ReplanCause turn2Cause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true);
    Check(turn2Cause == ReplanCause.ManualDivergence
        && !tracker.ShouldEstablishCompleteProjectionBaseline(turn2Cause, hasCompleteProjection: true),
        "Bug4: pure manual Turn 1 -> Turn 2 miss classifies as ManualDivergence without worsening baseline");

    // Turn 2 search completes; player again plays manually through Turn 3 and Turn 5.
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    tracker.ObserveInput("player");
    tracker.ObserveInput("player");
    ReplanCause turn3Cause = tracker.ClassifyContinuationMiss(currentTurn: 3, hasExpectedContinuation: true);
    Check(turn3Cause == ReplanCause.ManualDivergence
        && !tracker.ShouldEstablishCompleteProjectionBaseline(turn3Cause, hasCompleteProjection: true),
        "Bug4: pure manual Turn 2 -> Turn 3 miss stays ManualDivergence after route cursor advances");

    // Even if recording had no player events (e.g. null recording) and solver never completed Turn 4:
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    ReplanCause turn5Cause = tracker.ClassifyContinuationMiss(currentTurn: 5, hasExpectedContinuation: true);
    Check(turn5Cause == ReplanCause.ManualDivergence
        && !tracker.ShouldEstablishCompleteProjectionBaseline(turn5Cause, hasCompleteProjection: true),
        "Bug4: uncompleted previous turn (deploys=0) never misclassifies as StateMismatch");
}

// =========================================================================
// 2. Bug #4: Semi-auto & mid-turn / turn-setup manual divergence (#40/#13/#43)
// =========================================================================
{
    // Case 2a (#40 02200577): Turn 1 setup root captured at seq=0, player manually queues
    // 2 potions while setup choice is open, then solver activates turn-setup route and deploys Turn 1.
    ReplanDivergenceTracker tracker = new();
    long turn1SetupRootSeq = tracker.CurrentInputSequence;
    tracker.ObserveInput("system"); // HookAction (ToastyMittens)
    tracker.ObserveInput("player"); // UsePotionAction LIQUID_BRONZE
    tracker.ObserveInput("player"); // UsePotionAction FYSH_OIL
    tracker.ObserveInput("solver"); // Solver takeover selects setup card
    tracker.ObserveInput("system"); // ResumeAction
    // Route was solved from turn1SetupRootSeq (before manual potions), NOT current cursor!
    tracker.RecordValidatedRoute(turn1SetupRootSeq);
    tracker.ObserveInput("solver"); // Turn 1 actions + EndTurn
    tracker.RecordSolverTurnCompleted(1);

    ReplanCause turn2Cause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true);
    Check(turn2Cause == ReplanCause.ManualDivergence
        && !tracker.ShouldEstablishCompleteProjectionBaseline(turn2Cause, hasCompleteProjection: true),
        "Bug4: Turn 1 setup manual potions queued before activation classify Turn 2 miss as ManualDivergence (#40)");

    // After Turn 2 re-search from post-potion state, Turn 2 is fully solver-owned -> Turn 3 drift IS StateMismatch.
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    tracker.ObserveInput("solver");
    tracker.RecordSolverTurnCompleted(2);
    ReplanCause turn3Drift = tracker.ClassifyContinuationMiss(currentTurn: 3, hasExpectedContinuation: true);
    Check(turn3Drift == ReplanCause.StateMismatch
        && tracker.ShouldEstablishCompleteProjectionBaseline(turn3Drift, hasCompleteProjection: true),
        "Bug4: after re-search post-potion, clean Turn 2 solver deploy still detects real Turn 3 StateMismatch");
}

{
    // Case 2b (#13 739736f7): Turn 1 deployed by solver, Turn 2 setup choice made manually by player.
    ReplanDivergenceTracker tracker = new();
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    tracker.ObserveInput("solver");
    tracker.ObserveInput("solver");
    tracker.RecordSolverTurnCompleted(1);
    tracker.ObserveInput("system"); // Turn 2 hook
    tracker.ObserveInput("player"); // Manual ToastyMittens selection

    ReplanCause turn2Cause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true);
    Check(turn2Cause == ReplanCause.ManualDivergence
        && !tracker.ShouldEstablishCompleteProjectionBaseline(turn2Cause, hasCompleteProjection: true),
        "Bug4: manual Turn 2 setup choice after solver Turn 1 classifies as ManualDivergence (#13)");
}

{
    // Case 2c (#43 5041c3d2): Turn 1 deployed by solver, HoldYourTurn blocks EndTurn, player plays extra Strike.
    ReplanDivergenceTracker tracker = new();
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    tracker.ObserveInput("solver");
    tracker.RecordSolverTurnCompleted(1);
    tracker.ObserveInput("player"); // Extra Strike
    tracker.ObserveInput("player"); // Manual EndTurn

    ReplanCause turn2Cause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true);
    Check(turn2Cause == ReplanCause.ManualDivergence,
        "Bug4: manual actions after solver deploy classify Turn 2 miss as ManualDivergence (#43)");
}

{
    // Case 2d: Mid-turn manual play + explicit recalculate -> ManualDivergence, then solver deploys rest of turn.
    ReplanDivergenceTracker tracker = new();
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    Check(tracker.ClassifyExplicitRequest(hasPreviousResult: true, liveStateChanged: false) == ReplanCause.ExplicitRequest,
        "Bug4: explicit recalculate without state change stays ExplicitRequest");
    Check(tracker.ClassifyExplicitRequest(hasPreviousResult: true, liveStateChanged: true) == ReplanCause.ExplicitRequest,
        "Bug4: explicit recalculate without player input stays ExplicitRequest");

    tracker.ObserveInput("player");
    Check(tracker.ClassifyExplicitRequest(hasPreviousResult: true, liveStateChanged: true) == ReplanCause.ManualDivergence,
        "Bug4: explicit recalculate after mid-turn player input classifies as ManualDivergence");

    long newRootSeq = tracker.CurrentInputSequence;
    tracker.RecordValidatedRoute(newRootSeq);
    tracker.ObserveInput("solver");
    tracker.RecordSolverTurnCompleted(1);
    Check(tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true) == ReplanCause.StateMismatch,
        "Bug4: genuine drift after mid-turn re-search + solver deploy still triggers StateMismatch");
}

// =========================================================================
// 3. Bug #4: Genuine solver drift (deploys>=1) & continuation reuse
// =========================================================================
{
    ReplanDivergenceTracker tracker = new();
    tracker.RecordValidatedRoute(tracker.CurrentInputSequence);
    tracker.ObserveInput("solver");
    tracker.ObserveInput("system");
    tracker.ObserveInput("solver");
    tracker.RecordSolverTurnCompleted(1);

    ReplanCause driftCause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true);
    Check(driftCause == ReplanCause.StateMismatch
        && tracker.ShouldEstablishCompleteProjectionBaseline(driftCause, hasCompleteProjection: true),
        "Bug4: solver-only Turn 1 followed by unexpected Turn 2 diff reports StateMismatch + baseline");

    ReplanCause boundaryCause = tracker.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: false);
    Check(boundaryCause == ReplanCause.ContinuationMissing
        && !tracker.ShouldEstablishCompleteProjectionBaseline(boundaryCause, hasCompleteProjection: false),
        "Bug4: solver-only Turn 1 reaching boundary without Turn 2 cache reports ContinuationMissing");

    // Turn 1 manual play matched solver plan -> Turn 2 continuation REUSED advances validated baseline!
    ReplanDivergenceTracker reusedTracker = new();
    reusedTracker.RecordValidatedRoute(reusedTracker.CurrentInputSequence);
    reusedTracker.ObserveInput("player"); // Matches exact plan
    reusedTracker.ObserveInput("player");
    // Turn 2 SEARCH_REUSED validates live root:
    reusedTracker.RecordValidatedRoute(reusedTracker.CurrentInputSequence);
    reusedTracker.ObserveInput("solver");
    reusedTracker.RecordSolverTurnCompleted(2);

    ReplanCause turn3Cause = reusedTracker.ClassifyContinuationMiss(currentTurn: 3, hasExpectedContinuation: true);
    Check(turn3Cause == ReplanCause.StateMismatch
        && reusedTracker.ShouldEstablishCompleteProjectionBaseline(turn3Cause, hasCompleteProjection: true),
        "Bug4: continuation reuse resets baseline so subsequent solver-owned Turn 2 drift triggers StateMismatch");
}

// =========================================================================
// 4. Bug #4: BetterWorldline detection stays 100% intact & decoupled
// =========================================================================
{
    ReplanDivergenceTracker divergence = new();
    divergence.RecordValidatedRoute(divergence.CurrentInputSequence);
    divergence.ObserveInput("player"); // Player diverges on Turn 1 and finds a better line.
    Check(divergence.ClassifyContinuationMiss(currentTurn: 2, hasExpectedContinuation: true) == ReplanCause.ManualDivergence,
        "Bug4+Worldline: manual better-line play does not report StateMismatch on Turn 2");

    WorldlineValue anchor = new(true, 0, 0, false, -1000, 0, 10, 0, 4) { PlayerHp = 70, PlayerMaxHp = 80 };
    WorldlineValue playerBetter = new(true, 0, 0, false, -400, 0, 4, 0, 4) { PlayerHp = 76, PlayerMaxHp = 80 };
    WorldlineVerdict verdict = WorldlineComparison.Compare(anchor, playerBetter, preserveResources: false);
    WorldlineWitness witness = new("fight", "cp:anchor", "cp:better", 1, WorldlineWitnessKind.ReSearch,
        1, 2, anchor, playerBetter);
    Check(verdict == WorldlineVerdict.Improved
        && !WorldlineComparison.CanTighten(sameRoot: false, samePolicy: true, diverged: true, verdict)
        && WorldlineComparison.IsVictoryWitness(true, true, true)
        && WorldlineComparison.ToReportPayload(witness) is not null,
        "Bug4+Worldline: BetterWorldline comparison and witness payload remain intact");
}

// =========================================================================
// 5. Bug #3: DeferredChoiceObservationGate & ComputeRequiresSurface (#12 Tyranny + Furnace)
// =========================================================================
{
    // Case 5a: Async SignalPlayerChoiceBegun suspends across AfterSideTurnStart (Furnace adds SOVEREIGN_BLADE).
    List<string> liveHand = ["GAMMA_BLAST", "MIGHTY_WEAPON", "SPOILS_OF_BATTLE", "BRIGHTEST_FLAME", "PARRY", "CRUSH_UNDER"];
    List<string> events = [];
    List<string>? capturedSnapshot = null;
    bool? capturedRequiresSurface = null;
    Task? attachedCompletion = null;

    var gate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () =>
        {
            events.Add("emit");
            string[] snapshot = [.. liveHand];
            capturedSnapshot = [.. snapshot];
            capturedRequiresSurface = NativeChoiceGuards.ComputeRequiresSurface(
                NativeChoiceSurfaceKind.Hand, snapshot.Length, requestedMinSelect: 1, requireManualConfirmation: false);
            return new TestChoiceRequest(snapshot, capturedRequiresSurface.Value);
        },
        attachCompletion: (req, task) =>
        {
            req.Completion = task;
            attachedCompletion = task;
        });

    TaskCompletionSource signalBegun = new();
    TaskCompletionSource choiceCompletion = new();

    async Task SimulateFromHandAsync()
    {
        Check(gate.AttachSignalBegun(signalBegun.Task), "Bug3: incomplete SignalPlayerChoiceBegun defers observation");
        await signalBegun.Task;
        events.Add("from_hand_resumed");
        // Caller immediately mutates hand on resume (worst-case implicit choice test).
        liveHand.Remove("SOVEREIGN_BLADE");
        await choiceCompletion.Task;
    }

    Task fromHandTask = SimulateFromHandAsync();
    TestChoiceRequest? immediate = gate.CompleteInvocation(fromHandTask);
    Check(immediate == null && !gate.HasEmitted && capturedSnapshot == null,
        "Bug3: Prefix/Postfix does NOT freeze hand snapshot while SignalPlayerChoiceBegun is suspended");

    // Furnace triggers in AfterSideTurnStart while Tyranny's FromHand is suspended!
    liveHand.Add("SOVEREIGN_BLADE");

    // AutoPrePlay resumes SignalPlayerChoiceBegun.
    signalBegun.SetResult();
    Check(gate.HasEmitted
        && capturedSnapshot != null
        && capturedSnapshot.Count == 7
        && capturedSnapshot.Contains("SOVEREIGN_BLADE")
        && capturedRequiresSurface == true
        && ReferenceEquals(attachedCompletion, fromHandTask)
        && events.Count >= 1 && events[0] == "emit",
        "Bug3: deferred gate emits synchronously BEFORE caller resumes and captures dynamically forged SOVEREIGN_BLADE");

    // Calling EmitNow again is idempotent.
    int countBefore = events.Count;
    _ = gate.EmitNow();
    Check(events.Count == countBefore, "Bug3: DeferredChoiceObservationGate emits at most once");
    choiceCompletion.SetResult();
    fromHandTask.GetAwaiter().GetResult();
}

{
    // Case 5b: Transition from 1 card (implicit) -> 2 cards (visible surface) during suspension.
    List<string> liveHand = ["MIGHTY_WEAPON"];
    bool? capturedRequiresSurface = null;
    var gate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () =>
        {
            bool req = NativeChoiceGuards.ComputeRequiresSurface(
                NativeChoiceSurfaceKind.Hand, liveHand.Count, requestedMinSelect: 1, requireManualConfirmation: false);
            capturedRequiresSurface = req;
            return new TestChoiceRequest([.. liveHand], req);
        },
        attachCompletion: static (req, task) => req.Completion = task);

    TaskCompletionSource signalBegun = new();
    Check(gate.AttachSignalBegun(signalBegun.Task), "Bug3: 1-card initial hand still defers when SignalPlayerChoiceBegun suspends");
    _ = gate.CompleteInvocation(Task.CompletedTask);
    liveHand.Add("SOVEREIGN_BLADE");
    signalBegun.SetResult();
    Check(capturedRequiresSurface == true && gate.EmittedRequest?.Options.Length == 2,
        "Bug3: 1 -> 2 hand transition during suspension correctly upgrades RequiresSurface to true");
}

{
    // Case 5c: Transition from 2 cards -> 1 card during suspension downgrades RequiresSurface to false.
    List<string> liveHand = ["STRIKE", "DEFEND"];
    bool? capturedRequiresSurface = null;
    var gate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () =>
        {
            bool req = NativeChoiceGuards.ComputeRequiresSurface(
                NativeChoiceSurfaceKind.Hand, liveHand.Count, requestedMinSelect: 1, requireManualConfirmation: false);
            capturedRequiresSurface = req;
            return new TestChoiceRequest([.. liveHand], req);
        },
        attachCompletion: static (req, task) => req.Completion = task);

    TaskCompletionSource signalBegun = new();
    Check(gate.AttachSignalBegun(signalBegun.Task), "Bug3: 2-card initial hand defers when SignalPlayerChoiceBegun suspends");
    _ = gate.CompleteInvocation(Task.CompletedTask);
    liveHand.RemoveAt(1);
    signalBegun.SetResult();
    Check(capturedRequiresSurface == false && gate.EmittedRequest?.Options.Length == 1,
        "Bug3: 2 -> 1 hand transition during suspension correctly downgrades RequiresSurface to false");
}

{
    // Case 5d: Synchronous SignalPlayerChoiceBegun emits immediately in CompleteInvocation.
    int emitCount = 0;
    var gate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () =>
        {
            emitCount++;
            return new TestChoiceRequest(["A", "B"], requiresSurface: true);
        },
        attachCompletion: static (req, task) => req.Completion = task);

    Check(!gate.AttachSignalBegun(Task.CompletedTask),
        "Bug3: completed SignalPlayerChoiceBegun does not defer");
    Task fakeChoice = new TaskCompletionSource().Task;
    TestChoiceRequest? emitted = gate.CompleteInvocation(fakeChoice);
    Check(emitCount == 1 && emitted != null && ReferenceEquals(emitted.Completion, fakeChoice),
        "Bug3: synchronous path emits exactly once in CompleteInvocation with completion attached");
}

{
    // Case 5e: Canceled or faulted SignalPlayerChoiceBegun does not emit.
    int emitCount = 0;
    var canceledGate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () => { emitCount++; return new TestChoiceRequest([], false); },
        attachCompletion: static (_, _) => { });
    TaskCompletionSource canceled = new();
    canceledGate.AttachSignalBegun(canceled.Task);
    canceledGate.CompleteInvocation(Task.CompletedTask);
    canceled.SetCanceled();

    var faultedGate = new DeferredChoiceObservationGate<TestChoiceRequest>(
        emit: () => { emitCount++; return new TestChoiceRequest([], false); },
        attachCompletion: static (_, _) => { });
    TaskCompletionSource faulted = new();
    faultedGate.AttachSignalBegun(faulted.Task);
    faultedGate.CompleteInvocation(Task.CompletedTask);
    faulted.SetException(new InvalidOperationException("aborted"));

    Check(emitCount == 0 && !canceledGate.HasEmitted && !faultedGate.HasEmitted,
        "Bug3: canceled or faulted SignalPlayerChoiceBegun never emits stale request");
}

{
    // Case 5f: ComputeRequiresSurface matrix across all surfaces.
    Check(!NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.ChooseCard, 0, 0, false)
        && NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.ChooseCard, 1, 0, false)
        && !NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.HandUpgrade, 0, 1, false)
        && !NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.HandUpgrade, 1, 1, false)
        && NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.HandUpgrade, 2, 1, false)
        && !NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.Hand, 0, 1, true)
        && NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.Hand, 1, 1, true)
        && !NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.Hand, 1, 1, false)
        && NativeChoiceGuards.ComputeRequiresSurface(NativeChoiceSurfaceKind.CombatPile, 2, 1, false),
        "Bug3: ComputeRequiresSurface matches CardSelectCmd across all choice surfaces");
}

// =========================================================================
// 6. Bug #5: SelectHandAsync deselect wait & FindHandCardHolderAsync deadline (#10)
// =========================================================================
{
    Check(!NativeChoiceGuards.ShouldWaitAfterHandDeselect(0)
        && NativeChoiceGuards.ShouldWaitAfterHandDeselect(1)
        && NativeChoiceGuards.ShouldWaitAfterHandDeselect(4),
        "Bug5: post-deselect frame wait activates iff at least one highlighted card was deselected");

    Check(NativeChoiceGuards.ComputeHolderWaitDeadline(commitDeadline: 40_000, nowTick: 10_000) == 12_000
        && NativeChoiceGuards.ComputeHolderWaitDeadline(commitDeadline: 10_500, nowTick: 10_000) == 10_500
        && NativeChoiceGuards.ComputeHolderWaitDeadline(commitDeadline: 9_999, nowTick: 10_000) == 9_999
        && NativeChoiceGuards.ComputeHolderWaitDeadline(commitDeadline: long.MaxValue, nowTick: long.MaxValue - 10) == long.MaxValue,
        "Bug5: FindHandCardHolderAsync retry deadline bounds wait window without overflow");
}

// =========================================================================
// 7. #14 Defense Hardening: SelectChooseCardAsync openedAt > 0 guard (#14)
// =========================================================================
{
    Check(!NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 0, nowTicks: 100_000)
        && !NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 0, nowTicks: 0)
        && !NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 5_000, nowTicks: 4_999)
        && !NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 5_000, nowTicks: 5_000)
        && !NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 5_000, nowTicks: 5_350)
        && NativeChoiceGuards.HasChooseCardOpenGateElapsed(openedAtTicks: 5_000, nowTicks: 5_351),
        "Defense14: ChooseCard open gate requires openedAt > 0, rejects underflow, and enforces strict > 350ms");
}

// =========================================================================
// 8. Choice Overlay Occlusion (Map / Deck / Pile / Peek / Modal / Inspect / Stack)
// =========================================================================
{
    // 8a: Unlocked & locked classification across overlay surfaces (ChooseCard / Grid) and Hand.
    NativeChoiceSurfaceObservation visibleOverlay = new(
        IsHandSurface: false,
        SurfacePresent: true,
        SurfaceIsTopOfOverlayStack: true,
        SurfaceVisibleInTree: true,
        SurfacePeeking: false,
        HasOtherOverlayOnStack: false,
        GlobalOcclusion: NativeChoiceOcclusionReason.None);
    Check(NativeChoiceGuards.AssessUnlockedSurface(visibleOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.ExpectedVisible, NativeChoiceOcclusionReason.None),
        "Occlusion8a: unoccluded top overlay surface classifies as ExpectedVisible");

    foreach (NativeChoiceOcclusionReason globalReason in new[]
             {
                 NativeChoiceOcclusionReason.Map,
                 NativeChoiceOcclusionReason.Capstone,
                 NativeChoiceOcclusionReason.Modal,
                 NativeChoiceOcclusionReason.InspectCard,
                 NativeChoiceOcclusionReason.InspectRelic,
                 NativeChoiceOcclusionReason.Feedback,
             })
    {
        // Overlay hidden by Map/Capstone (VisibleInTree=false) AND vanilla ShowOverlays quirk (VisibleInTree=true while Capstone/Inspect open).
        NativeChoiceSurfaceObservation hiddenOverlay = visibleOverlay with
        {
            SurfaceVisibleInTree = false,
            GlobalOcclusion = globalReason,
        };
        NativeChoiceSurfaceObservation visibleUnderGlobal = visibleOverlay with
        {
            SurfaceVisibleInTree = true,
            GlobalOcclusion = globalReason,
        };
        NativeChoiceSurfaceObservation handUnderGlobal = new(
            IsHandSurface: true,
            SurfacePresent: true,
            SurfaceIsTopOfOverlayStack: false,
            SurfaceVisibleInTree: true,
            SurfacePeeking: false,
            HasOtherOverlayOnStack: false,
            GlobalOcclusion: globalReason);

        Check(NativeChoiceGuards.AssessUnlockedSurface(hiddenOverlay)
                == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, globalReason)
            && NativeChoiceGuards.AssessUnlockedSurface(visibleUnderGlobal)
                == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, globalReason)
            && NativeChoiceGuards.AssessUnlockedSurface(handUnderGlobal)
                == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, globalReason)
            && NativeChoiceGuards.AssessLockedSurface(hiddenOverlay, surfaceLive: true, requestPending: true, handSelectionValid: true)
                == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.CoveredByOtherOverlay, globalReason)
            && NativeChoiceGuards.AssessLockedSurface(handUnderGlobal, surfaceLive: true, requestPending: true, handSelectionValid: true)
                == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.CoveredByOtherOverlay, globalReason),
            $"Occlusion8a: global occluder {globalReason} pauses both overlay and hand surfaces even when node stays VisibleInTree");
    }

    // 8b: Peek mode (小眼睛) on both overlay (ChooseCard/Grid) and Hand keeps root VisibleInTree=true yet must pause.
    NativeChoiceSurfaceObservation peekingOverlay = visibleOverlay with { SurfacePeeking = true };
    NativeChoiceSurfaceObservation peekingHand = new(
        IsHandSurface: true,
        SurfacePresent: true,
        SurfaceIsTopOfOverlayStack: false,
        SurfaceVisibleInTree: true,
        SurfacePeeking: true,
        HasOtherOverlayOnStack: false,
        GlobalOcclusion: NativeChoiceOcclusionReason.None);
    Check(NativeChoiceGuards.AssessUnlockedSurface(peekingOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.Peek)
        && NativeChoiceGuards.AssessUnlockedSurface(peekingHand)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.Peek)
        && NativeChoiceGuards.AssessLockedSurface(peekingOverlay, surfaceLive: true, requestPending: true, handSelectionValid: true)
            == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.Peek)
        && NativeChoiceGuards.AssessLockedSurface(peekingHand, surfaceLive: true, requestPending: true, handSelectionValid: true)
            == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.Peek),
        "Occlusion8b: Peek mode (NPeekButton.IsPeeking) classifies as CoveredByOtherOverlay(Peek) for overlay and hand");

    // 8c: Deep NOverlayStack lookup — buried choice overlay stays occluded, hand under any overlay stays occluded,
    // while genuinely missing or inexplicably hidden surface without any occluder stays Missing (consumes timeout).
    NativeChoiceSurfaceObservation buriedOverlay = visibleOverlay with
    {
        SurfaceIsTopOfOverlayStack = false,
        SurfaceVisibleInTree = false,
        HasOtherOverlayOnStack = true,
    };
    NativeChoiceSurfaceObservation handUnderOverlay = new(
        IsHandSurface: true,
        SurfacePresent: true,
        SurfaceIsTopOfOverlayStack: false,
        SurfaceVisibleInTree: true,
        SurfacePeeking: false,
        HasOtherOverlayOnStack: true,
        GlobalOcclusion: NativeChoiceOcclusionReason.None);
    NativeChoiceSurfaceObservation unoccludedHiddenOverlay = visibleOverlay with { SurfaceVisibleInTree = false };
    NativeChoiceSurfaceObservation genuinelyMissingOverlay = visibleOverlay with
    {
        SurfacePresent = false,
        SurfaceIsTopOfOverlayStack = false,
        SurfaceVisibleInTree = false,
    };
    Check(NativeChoiceGuards.AssessUnlockedSurface(buriedOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.OverlayStack)
        && NativeChoiceGuards.AssessLockedSurface(buriedOverlay, surfaceLive: true, requestPending: true, handSelectionValid: true)
            == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.OverlayStack)
        && NativeChoiceGuards.AssessUnlockedSurface(handUnderOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.CoveredByOtherOverlay, NativeChoiceOcclusionReason.OverlayStack)
        && NativeChoiceGuards.AssessUnlockedSurface(unoccludedHiddenOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.Missing, NativeChoiceOcclusionReason.None)
        && NativeChoiceGuards.AssessLockedSurface(unoccludedHiddenOverlay, surfaceLive: true, requestPending: true, handSelectionValid: true)
            == new NativeChoiceLockedSurfaceAssessment(false, NativeChoiceSurfaceState.Missing, NativeChoiceOcclusionReason.None)
        && NativeChoiceGuards.AssessUnlockedSurface(genuinelyMissingOverlay)
            == new NativeChoiceSurfaceAssessment(NativeChoiceSurfaceState.Missing, NativeChoiceOcclusionReason.None),
        "Occlusion8c: buried stack screen pauses while unoccluded missing/hidden surface consumes timeout budget");

    // 8d: WaitBudget pauses during >35s occlusion (Map -> Capstone -> Peek) and still times out cleanly afterward.
    NativeChoiceWaitBudget commitBudget = new(startedAt: 1_000, timeoutMilliseconds: 30_000);
    Check(!commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 1_200, chargeWhenVisible: true)
        && commitBudget.RemainingMilliseconds == 29_800,
        "Occlusion8d: unoccluded commit wait deducts active elapsed ms");
    // Simulate 45 seconds of player viewing Map -> Deck/Pile -> Peek (total > 35s!).
    Check(!commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, 21_200, chargeWhenVisible: true)
        && !commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, 36_200, chargeWhenVisible: true)
        && !commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, 46_200, chargeWhenVisible: true)
        && commitBudget.RemainingMilliseconds == 29_800,
        "Occlusion8d: 45s of Map/Deck/Peek occlusion pauses commit timeout budget with 0ms deducted");
    // Occlusion clears: immediate recovery with full remaining budget, then if stuck unready for 29.8s, still times out!
    Check(!commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 46_216, chargeWhenVisible: true)
        && !commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 75_999, chargeWhenVisible: true)
        && commitBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 76_000, chargeWhenVisible: true),
        "Occlusion8d: after occlusion clears, genuinely unready surface still times out within remaining active budget");

    // 8e: Hand holder retry budget (2s) also pauses during >35s occlusion and expires cleanly when unoccluded.
    NativeChoiceWaitBudget holderBudget = new(startedAt: 5_000, timeoutMilliseconds: NativeChoiceGuards.HandCardHolderRetryMilliseconds);
    Check(!holderBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 5_500, chargeWhenVisible: true)
        && !holderBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, 45_500, chargeWhenVisible: true)
        && holderBudget.RemainingMilliseconds == 1_500
        && !holderBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 46_999, chargeWhenVisible: true)
        && holderBudget.AdvanceAndIsExpired(NativeChoiceSurfaceState.ExpectedVisible, 47_000, chargeWhenVisible: true),
        "Occlusion8e: hand card holder 2s retry window pauses during 40s occlusion and expires after remaining 1.5s active wait");

    // 8f: Post-occlusion settle gate adds 0 frames on happy path, 1 settle frame after occlusion, and re-arms on re-occlusion.
    NativeChoiceOcclusionSettleGate settleGate = default;
    Check(!settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible)
        && !settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.CoveredByOtherOverlay)
        && settleGate.WasOccluded
        && settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible)
        && !settleGate.WasOccluded
        && !settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible),
        "Occlusion8f: settle gate adds zero latency unoccluded and exactly 1 frame after occlusion recovery");
    Check(!settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.CoveredByOtherOverlay)
        && settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible)
        && !settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.CoveredByOtherOverlay)
        && settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible)
        && !settleGate.ObserveAndNeedsSettleFrame(NativeChoiceSurfaceState.ExpectedVisible),
        "Occlusion8f: settle gate re-arms cleanly if player re-opens Map/Deck/Peek during settle frame");

    // 8g: Immediate clean exit while occluded when native request completes, surface dies/pops, hand exits, or token cancels.
    NativeChoiceSurfaceObservation occludedOverlay = visibleOverlay with
    {
        SurfaceVisibleInTree = false,
        GlobalOcclusion = NativeChoiceOcclusionReason.Map,
    };
    NativeChoiceSurfaceObservation removedOverlayWhileMapOpen = occludedOverlay with { SurfacePresent = false };
    NativeChoiceSurfaceObservation occludedHand = new(
        IsHandSurface: true,
        SurfacePresent: true,
        SurfaceIsTopOfOverlayStack: false,
        SurfaceVisibleInTree: true,
        SurfacePeeking: false,
        HasOtherOverlayOnStack: false,
        GlobalOcclusion: NativeChoiceOcclusionReason.Capstone);
    Check(NativeChoiceGuards.AssessLockedSurface(occludedOverlay, surfaceLive: true, requestPending: false, handSelectionValid: true).IsFatalMismatch
        && NativeChoiceGuards.AssessLockedSurface(occludedOverlay, surfaceLive: false, requestPending: true, handSelectionValid: true).IsFatalMismatch
        && NativeChoiceGuards.AssessLockedSurface(removedOverlayWhileMapOpen, surfaceLive: true, requestPending: true, handSelectionValid: true).IsFatalMismatch
        && NativeChoiceGuards.AssessLockedSurface(occludedHand, surfaceLive: true, requestPending: true, handSelectionValid: false).IsFatalMismatch,
        "Occlusion8g: completed request, freed/removed surface, or exited hand selection aborts immediately even during occlusion");

    using CancellationTokenSource cts = new();
    bool canceledCleanly = false;
    Task occludedWaitLoop = Task.Run(async () =>
    {
        NativeChoiceWaitBudget wait = new(0, 30_000);
        long simulatedTick = 0;
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                simulatedTick += 10_000;
                if (wait.AdvanceAndIsExpired(NativeChoiceSurfaceState.CoveredByOtherOverlay, simulatedTick, chargeWhenVisible: true))
                    throw new InvalidOperationException("Occluded wait must not time out while covered.");
                await Task.Delay(5, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            canceledCleanly = true;
        }
    });
    Task.Delay(25).GetAwaiter().GetResult();
    cts.Cancel();
    occludedWaitLoop.GetAwaiter().GetResult();
    Check(canceledCleanly,
        "Occlusion8g: canceling deployment/full-auto/combat immediately terminates occluded wait loop without leak");
}

Console.WriteLine("RUNTIME_REPLAN_AND_CHOICE_CHECKS_OK");

internal sealed class TestChoiceRequest(string[] options, bool requiresSurface)
{
    public string[] Options { get; } = options;
    public bool RequiresSurface { get; } = requiresSurface;
    public Task? Completion { get; set; }
}
