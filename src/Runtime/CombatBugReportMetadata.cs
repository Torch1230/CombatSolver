using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Freeze display labels and stable model IDs on the main thread, including defeated enemies.
internal static class CombatBugReportMetadata
{
    internal const string EntryPath = "report.json";
    internal const string TriageSummaryEntryPath = "triage-summary.json";
    internal const int MaximumBytes = 256 * 1024;

    internal static string? NormalizeGameMode(GameMode mode)
        => mode is GameMode.Standard or GameMode.Dread or GameMode.Blitz or GameMode.Daily
            ? mode.ToString()
            : null;

    internal static BugReportCombat CaptureCombat(CombatState state, string sessionId, BugReportCombat? previous)
    {
        var player = LocalContext.GetMe(state);
        BugReportMonster[] monsters = (previous?.Monsters ?? [])
            .Concat(state.Enemies.Where(enemy => enemy.Monster != null)
                .Select(enemy => new BugReportMonster(enemy.Monster!.Id.Entry, enemy.Name)))
            .DistinctBy(monster => monster.Id).OrderBy(monster => monster.Id, StringComparer.Ordinal).ToArray();
        return new BugReportCombat(
            sessionId,
            state.Encounter?.Id.Entry,
            state.Encounter?.Title.GetFormattedText(),
            state.Encounter?.RoomType.ToString(),
            player?.Character.Id.Entry,
            player?.Character.Title.GetFormattedText(),
            monsters,
            state.RunState.AscensionLevel,
            state.RunState.CurrentActIndex + 1,
            state.RunState.TotalFloor,
            SolverController.ControlModeForBugReport,
            NormalizeGameMode(state.RunState.GameMode),
            state.Dominion?.Id.Entry,
            SolverController.EngineBackendForBugReport);
    }

    internal static BugReportHostIdentity CaptureHostIdentity()
    {
        ReleaseInfo? release = ReleaseInfoManager.Instance.ReleaseInfo;
        return new BugReportHostIdentity(
            CombatBugReportDescription.CurrentModVersion,
            release?.Version,
            release?.Commit,
            PlatformUtil.GetPlayerNameRaw(
                PlatformUtil.PrimaryPlatform,
                PlatformUtil.GetLocalPlayerId(PlatformUtil.PrimaryPlatform)),
            RunStatistics.Snapshot,
            RunStatistics.Failure);
    }

    internal static string Serialize(
        string reportId,
        string? description,
        BugReportCombat? combat,
        CombatBugReportClassificationSnapshot classification,
        WorldlineWitness? worldline = null,
        BugReportTriageBlock? triage = null)
        => SerializeWithIdentity(
            reportId,
            description,
            combat,
            classification,
            CaptureHostIdentity(),
            worldline,
            triage);

    internal static string SerializeWithIdentity(
        string reportId,
        string? description,
        BugReportCombat? combat,
        CombatBugReportClassificationSnapshot classification,
        BugReportHostIdentity identity,
        WorldlineWitness? worldline = null,
        BugReportTriageBlock? triage = null,
        DateTimeOffset? createdAt = null)
        => CombatBugReportDescription.SerializeReportMetadataJson(
            reportId,
            description,
            combat,
            classification,
            identity,
            worldline,
            triage,
            createdAt);
}
