using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.FeedbackScreen;
using STS2RitsuLib.Patching.Models;

namespace CombatSolver;

internal sealed class SolverTextInputPatch : IPatchMethod
{
    public static string PatchId => "combat_solver_text_input";
    public static string Description => "保留求解器文本编辑焦点";

    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(NControllerManager), nameof(Node._Input), [typeof(InputEvent)]),
        new(typeof(NGame), nameof(Node._Input), [typeof(InputEvent)]),
        new(typeof(NFeedbackScreenOpener), nameof(Node._Input), [typeof(InputEvent)]),
        new(typeof(NMouseCardPlay), nameof(Node._Input), [typeof(InputEvent)]),
        new(typeof(NTargetManager), nameof(Node._Input), [typeof(InputEvent)]),
    ];

    // These callbacks run before the GUI. Skip their keyboard actions and let
    // the original key continue through the viewport to the focused editor.
    public static bool Prefix(Node __instance, InputEvent __0)
        => __0 is not InputEventKey || SolverOverlayInputBridge.GetTextInputScope(__instance.GetViewport()) == null;
}
