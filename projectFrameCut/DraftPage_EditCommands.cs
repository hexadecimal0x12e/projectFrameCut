namespace projectFrameCut;

public partial class DraftPage
{
#if WINDOWS
    private readonly SemaphoreSlim _editorShortcutOwners = new(0);
    private readonly List<Microsoft.UI.Xaml.Input.KeyboardAccelerator> _pausedShortcuts = [];

    internal void PauseDraftShortcuts()
    {
        if (_editorShortcutOwners.Release() != 0) return;
        foreach (var menu in MenuBarItems)
        {
            foreach (var (_, item) in EnumerateMenuItems(menu, "0"))
            {
                if (item.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.MenuFlyoutItem nativeItem) continue;
                foreach (var shortcut in nativeItem.KeyboardAccelerators)
                {
                    if (!shortcut.IsEnabled) continue;
                    shortcut.IsEnabled = false;
                    _pausedShortcuts.Add(shortcut);
                }
            }
        }
    }

    internal void ResumeDraftShortcuts()
    {
        if (!_editorShortcutOwners.Wait(0) || _editorShortcutOwners.CurrentCount != 0) return;
        foreach (var shortcut in _pausedShortcuts)
            shortcut.IsEnabled = true;
        _pausedShortcuts.Clear();
    }
#endif
}
