using Godot;

namespace CombatSolver;

internal sealed partial class SolverOverlayInputBridge : Node
{
    public override void _Input(InputEvent inputEvent)
    {
        if (inputEvent is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
            SolverOverlay.CompletePointerGesture();
        if (!Handle(inputEvent))
            return;
        GetViewport().SetInputAsHandled();
    }

    public override void _ShortcutInput(InputEvent inputEvent)
    {
        // Native text editing runs before this callback. Stop leftover keys before
        // the game's action mapper and other unhandled-input listeners see them.
        if (inputEvent is InputEventKey && GetTextInputScope(GetViewport()) is { } scope
            && scope is not BugReportUploadDialog)
            GetViewport().SetInputAsHandled();
    }

    internal static Node? GetTextInputScope(Viewport viewport)
    {
        Control? editor = viewport.GuiGetFocusOwner();
        if (editor is not (LineEdit or TextEdit) || !editor.IsVisibleInTree())
            return null;

        for (Node? parent = editor.GetParent(); parent != null; parent = parent.GetParent())
        {
            if (parent is BugReportUploadDialog dialog)
                return dialog.IsInteractive ? dialog : null;
            if (parent is SolverSettingsPanel or SolverGrowthStrategyPanel or SolverPotionStrategyPanel or SolverRelicStrategyPanel)
                return parent;
        }
        return null;
    }

    internal bool Handle(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventKey
            {
                Pressed: true,
                Echo: false,
                CtrlPressed: true,
                AltPressed: false,
                ShiftPressed: false,
                MetaPressed: false,
                Keycode: Key.F9,
            }
            || BugReportUploadDialog.IsOpen
            || GetTextInputScope(GetViewport()) != null)
        {
            return false;
        }
        return SolverOverlay.ToggleVisibilityFromShortcut();
    }
}
