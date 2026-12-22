using System.Windows.Input;

namespace SystemOptimizer.Components;

/// <summary>
/// Exact modifier checks for the window shortcuts. AltGr reports as Ctrl+Alt, so testing only for the Ctrl flag
/// would swallow characters such as @ and # on many keyboard layouts.
/// </summary>
internal static class ShortcutKeys
{
    public static bool IsCtrlOnly(ModifierKeys modifiers) => modifiers == ModifierKeys.Control;

    public static bool IsCtrlShiftOnly(ModifierKeys modifiers) => modifiers == (ModifierKeys.Control | ModifierKeys.Shift);
}