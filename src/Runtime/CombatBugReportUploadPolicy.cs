using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Timeline;

namespace CombatSolver;

// Upload guidance concerns this combat's content and runtime environment integrity,
// independently of simulation admission.
internal sealed class CombatBugReportUploadPolicy
{
    private readonly record struct VanillaModelHashStatus(
        uint? ModelIdHash,
        uint? ExpectedVanillaModelIdHash,
        bool? MatchesVanilla);

    private static readonly object CacheGate = new();
    private static int _assemblyLoadVersion;
    private static int _cachedAssemblyVersion = -1;
    private static bool _cachedVanillaGatePassed;
    private static uint? _cachedModelIdHash;
    private static EnvironmentClassification? _cachedEnvironment;
    private static uint _cachedVanillaCheckHash;
    private static bool _hasCachedVanillaModelCheck;
    private static bool _cachedProcessMatchesVanilla;

    static CombatBugReportUploadPolicy()
    {
        AppDomain.CurrentDomain.AssemblyLoad += static (_, _) => Interlocked.Increment(ref _assemblyLoadVersion);
    }

    public bool VanillaContentGatePassed { get; private set; } = true;

    public bool AllowsPlayerUploadGuidance
        => CombatBugReportDescription.EvaluateUploadGuidance(
            VanillaContentGatePassed,
            CaptureEnvironmentClassification());

    public void Observe(CombatState combat)
    {
        if (VanillaContentGatePassed && EnumerateContent(combat).Any(IsThirdPartyContent))
            VanillaContentGatePassed = false;
    }

    public EnvironmentClassification CaptureEnvironmentClassification(
        uint? overrideModelIdHash = null,
        bool forceRefresh = false)
        => CaptureEnvironmentClassification(VanillaContentGatePassed, overrideModelIdHash, forceRefresh);

    public string FormatNonVanillaUploadNoticeRichText()
        => FormatNonVanillaUploadNoticeRichText(CaptureEnvironmentClassification());

    internal static EnvironmentClassification CaptureEnvironmentClassification(
        bool vanillaContentGatePassed,
        uint? overrideModelIdHash = null,
        bool forceRefresh = false)
    {
        VanillaModelHashStatus hashStatus = CaptureVanillaModelHashStatus(overrideModelIdHash);
        int currentVersion = Volatile.Read(ref _assemblyLoadVersion);
        if (!forceRefresh)
        {
            lock (CacheGate)
            {
                if (_cachedEnvironment != null
                    && _cachedAssemblyVersion == currentVersion
                    && _cachedVanillaGatePassed == vanillaContentGatePassed
                    && _cachedModelIdHash == hashStatus.ModelIdHash)
                {
                    return _cachedEnvironment;
                }
            }
        }

        Dictionary<Assembly, bool> affectsGameplayByAssembly = BuildModAffectsGameplayMap();
        EnvironmentClassification classified = LoadedAssemblyClassifier.CaptureCurrentDomain(
            modelIdHash: hashStatus.ModelIdHash,
            expectedVanillaModelIdHash: hashStatus.ExpectedVanillaModelIdHash,
            modelHashMatchesVanilla: hashStatus.MatchesVanilla,
            vanillaContentGatePassed: vanillaContentGatePassed,
            affectsGameplayResolver: assembly =>
                affectsGameplayByAssembly.TryGetValue(assembly, out bool affectsGameplay)
                    ? affectsGameplay
                    : null);

        lock (CacheGate)
        {
            _cachedAssemblyVersion = currentVersion;
            _cachedVanillaGatePassed = vanillaContentGatePassed;
            _cachedModelIdHash = hashStatus.ModelIdHash;
            _cachedEnvironment = classified;
        }
        return classified;
    }

    internal static string FormatNonVanillaUploadNoticeRichText(EnvironmentClassification environment)
    {
        if (!environment.HasNonVanillaOrSuspiciousEnvironment)
            return string.Empty;
        string reasons = environment.SuspiciousEnvFlags.Length > 0
            ? string.Join(
                SolverText.Get("、"),
                environment.SuspiciousEnvFlags.Select(LocalizeEnvironmentFlag))
            : SolverText.Get("非原版环境");
        return $"[color={SolverUiTokens.Palette.TextMutedHex}]" +
               SolverText.Format($"检测到非原版或第三方环境（{reasons}），可能无法离线复现；仍可在设置页手动上传问题包。") +
               "[/color]";
    }

    private static string LocalizeEnvironmentFlag(string flag)
        => flag switch
        {
            LoadedAssemblyClassifier.FlagModelHashMismatch => SolverText.Get("模型哈希与原版不一致"),
            LoadedAssemblyClassifier.FlagTrainerIpc => SolverText.Get("修改器/外部注入"),
            LoadedAssemblyClassifier.FlagMobilePort => SolverText.Get("移动端移植环境"),
            LoadedAssemblyClassifier.FlagTimelineOrTurnHookMod => SolverText.Get("时间线/回合钩子 Mod"),
            LoadedAssemblyClassifier.FlagThirdPartyContent => SolverText.Get("第三方机制 Mod"),
            _ => flag,
        };

    private static VanillaModelHashStatus CaptureVanillaModelHashStatus(uint? overrideModelIdHash)
    {
        uint currentProcessHash = ModelIdSerializationCache.Hash;
        uint? reportedHash = overrideModelIdHash is > 0u
            ? overrideModelIdHash
            : currentProcessHash > 0u
                ? currentProcessHash
                : null;
        if (currentProcessHash == 0u)
            return new VanillaModelHashStatus(reportedHash, null, null);

        bool processMatchesVanilla = EvaluateProcessVanillaModelMatch(currentProcessHash);
        uint? expectedVanilla = processMatchesVanilla ? currentProcessHash : null;
        bool matchesVanilla = processMatchesVanilla
            && (reportedHash == null || reportedHash.Value == currentProcessHash);
        return new VanillaModelHashStatus(reportedHash, expectedVanilla, matchesVanilla);
    }

    private static bool EvaluateProcessVanillaModelMatch(uint currentProcessHash)
    {
        lock (CacheGate)
        {
            if (_hasCachedVanillaModelCheck && _cachedVanillaCheckHash == currentProcessHash)
                return _cachedProcessMatchesVanilla;
        }

        Assembly baseGame = AssemblyInfo.BaseGame ?? typeof(CombatState).Assembly;
        Dictionary<Assembly, Mod>? modMap = AssemblyInfo.ModMap;
        bool hasGameplayModModel = false;
        foreach (AbstractModel model in ModelDb.All)
        {
            Type type = model.GetType();
            if (type.Assembly == baseGame)
                continue;
            Mod? mod = modMap != null && modMap.TryGetValue(type.Assembly, out Mod? found)
                ? found
                : null;
            if (mod?.manifest?.affectsGameplay ?? true)
            {
                hasGameplayModModel = true;
                break;
            }
        }

        bool hasModEpoch = !hasGameplayModModel
            && EpochModel.AllEpochs.Any(type => type.Assembly != baseGame);
        bool matchesVanilla = !hasGameplayModModel && !hasModEpoch;

        lock (CacheGate)
        {
            _cachedVanillaCheckHash = currentProcessHash;
            _cachedProcessMatchesVanilla = matchesVanilla;
            _hasCachedVanillaModelCheck = true;
        }
        return matchesVanilla;
    }

    private static Dictionary<Assembly, bool> BuildModAffectsGameplayMap()
    {
        Dictionary<Assembly, bool> map = [];
        if (ModManager.State != ModManagerState.Initialized)
            return map;
        foreach (Mod mod in ModManager.Mods)
        {
            if (mod.state != ModLoadState.Loaded)
                continue;
            bool affectsGameplay = mod.manifest?.affectsGameplay ?? true;
            foreach (Assembly assembly in mod.assemblies)
                map[assembly] = affectsGameplay;
        }
        return map;
    }

    private static bool IsThirdPartyContent(AbstractModel model)
    {
        var mod = AssemblyInfo.ModForType(model.GetType(), out bool isBaseGame);
        return !isBaseGame && mod != null;
    }

    private static IEnumerable<AbstractModel> EnumerateContent(CombatState combat)
    {
        foreach (var player in combat.Players)
        {
            yield return player.Character;
            foreach (var relic in player.Relics) yield return relic;
            for (int slot = 0; slot < player.PotionSlots.Count; slot++)
                if (player.GetPotionAtSlotIndex(slot) is { } potion) yield return potion;
            foreach (var card in player.Deck.Cards)
                foreach (var content in CardContent(card)) yield return content;
            if (player.PlayerCombatState is not { } state) continue;
            foreach (var card in state.AllCards)
                foreach (var content in CardContent(card)) yield return content;
            foreach (var orb in state.OrbQueue.Orbs) yield return orb;
        }
        foreach (var creature in combat.Creatures)
        {
            if (creature.Monster is { } monster) yield return monster;
            foreach (var power in creature.Powers) yield return power;
        }
    }

    private static IEnumerable<AbstractModel> CardContent(CardModel card)
    {
        yield return card;
        if (card.Enchantment is { } enchantment) yield return enchantment;
        if (card.Affliction is { } affliction) yield return affliction;
    }
}
