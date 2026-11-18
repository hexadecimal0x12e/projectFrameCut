using Microsoft.Graphics.Display;

namespace projectFrameCut.Platforms.Windows;

internal sealed class HdrPreviewDisplayMonitor : IDisposable
{
    private readonly DisplayInformation _display;
    private readonly Action<bool> _changed;
    public bool IsHdr { get; private set; }

    public HdrPreviewDisplayMonitor(Microsoft.Maui.Controls.Window window, Action<bool> changed)
    {
        _changed = changed;
        var native = (Microsoft.UI.Xaml.Window)window.Handler!.PlatformView!;
        _display = DisplayInformation.CreateForWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(
            WinRT.Interop.WindowNative.GetWindowHandle(native)));
        IsHdr = _display.GetAdvancedColorInfo().CurrentAdvancedColorKind == DisplayAdvancedColorKind.HighDynamicRange;
        _display.AdvancedColorInfoChanged += OnColorInfoChanged;
    }

    private void OnColorInfoChanged(DisplayInformation sender, object args)
    {
        IsHdr = sender.GetAdvancedColorInfo().CurrentAdvancedColorKind == DisplayAdvancedColorKind.HighDynamicRange;
        _changed(IsHdr);
    }

    public void Dispose()
    {
        _display.AdvancedColorInfoChanged -= OnColorInfoChanged;
        _display.Dispose();
    }
}
