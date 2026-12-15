using System.Windows.Input;

namespace WayPoint.App;

internal enum WorkspaceShortcut
{
    NewConnection,
    NewFolder,
    CloseSession,
    ConnectionProperties,
    Duplicate,
    Refresh
}

/// <summary>Resolves global workspace commands while preserving text-entry shortcuts.</summary>
internal static class WorkspaceShortcutResolver
{
    public static WorkspaceShortcut? Resolve(Key key, ModifierKeys modifiers, bool textEntryFocused)
    {
        if (textEntryFocused) return null;

        return (key, modifiers) switch
        {
            (Key.N, ModifierKeys.Control) => WorkspaceShortcut.NewConnection,
            (Key.N, ModifierKeys.Control | ModifierKeys.Shift) => WorkspaceShortcut.NewFolder,
            (Key.W, ModifierKeys.Control) => WorkspaceShortcut.CloseSession,
            (Key.Enter, ModifierKeys.Alt) => WorkspaceShortcut.ConnectionProperties,
            (Key.D, ModifierKeys.Control) => WorkspaceShortcut.Duplicate,
            (Key.F5, ModifierKeys.None) => WorkspaceShortcut.Refresh,
            _ => null
        };
    }
}
