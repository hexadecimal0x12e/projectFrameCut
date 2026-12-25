using System.Drawing;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using Point = System.Drawing.Point;

namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class InteractableEditorInteractiveFlowTests
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SwMaximize = 3;

    private static void BringToForegroundAndMaximize(AppSession session)
    {
        var hwnd = session.MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, SwMaximize);
            SetForegroundWindow(hwnd);
        }
        session.MainWindow.Focus();
        Wait.UntilInputIsProcessed();
        Thread.Sleep(350);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    private static void SendMouseAbsolute(int x, int y, uint flags)
    {
        var vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        var vy = GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        var vw = Math.Max(1, GetSystemMetrics(78)); // SM_CXVIRTUALSCREEN
        var vh = Math.Max(1, GetSystemMetrics(79)); // SM_CYVIRTUALSCREEN

        var normX = (int)Math.Round(((x - vx) * 65535.0) / (vw - 1));
        var normY = (int)Math.Round(((y - vy) * 65535.0) / (vh - 1));

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT
            {
                dx = normX,
                dy = normY,
                dwFlags = flags | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void DragBetweenPoints(AppSession session, Point start, Point end, int steps = 20, int stepDelayMs = 16)
    {
        BringToForegroundAndMaximize(session);
        SendMouseAbsolute(start.X, start.Y, MOUSEEVENTF_MOVE);
        Thread.Sleep(120);
        SendMouseAbsolute(start.X, start.Y, MOUSEEVENTF_LEFTDOWN);
        Thread.Sleep(100);
        for (int i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var x = (int)Math.Round(start.X + (end.X - start.X) * t);
            var y = (int)Math.Round(start.Y + (end.Y - start.Y) * t);
            SendMouseAbsolute(x, y, MOUSEEVENTF_MOVE);
            Thread.Sleep(stepDelayMs);
        }
        Thread.Sleep(100);
        SendMouseAbsolute(end.X, end.Y, MOUSEEVENTF_LEFTUP);
        Wait.UntilInputIsProcessed();
        Thread.Sleep(350);
    }

    [TestMethod]
    public void InteractableEditor_RealMouseDragResizeAndLockLayout_WorkOnClip()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_Editor_DragResize");
        BringToForegroundAndMaximize(session);

        // Add a real solid color clip onto Track 0 and select it
        var clipLabel = DraftUiTestHelpers.AddSolidColorClipOnTrack0(session);
        session.ClickElementCenter(clipLabel);
        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_TabView", TimeSpan.FromSeconds(10)));

        // Move the clip to frame 0 so it sits directly under the playhead and renders in InteractableEditor
        session.ClickByAutomationId("ClipInfo_TabView_Tab_timing_Label", TimeSpan.FromSeconds(10));
        session.SetTextByAutomationId("ClipInfo_Timing_StartEntry", "0");
        session.ClickByAutomationId("ClipInfo_Timing_ApplyButton");
        Thread.Sleep(600);

        // Ensure canvas and clip overlay are present in the live editor
        var canvas = session.FindByAutomationId("Editor_Canvas", TimeSpan.FromSeconds(10));
        var canvasRect = canvas.BoundingRectangle;
        Assert.IsGreaterThan(100, canvasRect.Width, "Editor_Canvas should have positive width.");
        Assert.IsGreaterThan(100, canvasRect.Height, "Editor_Canvas should have positive height.");

        // Close options overlay if it happened to be open, then trigger a preview refresh
        var closeOptions = session.TryFindByAutomationId("Editor_CloseOptionsButton", TimeSpan.FromMilliseconds(500));
        if (closeOptions is not null)
        {
            session.ClickElementCenter(closeOptions);
            Thread.Sleep(200);
        }
        session.ClickByAutomationId("Editor_RefreshButton");
        var overlay = session.FindByAutomationIdPrefix("Editor_ClipVisual_", TimeSpan.FromSeconds(20));
        var overlayIdSuffix = overlay.AutomationId["Editor_ClipVisual_".Length..];
        var beforeResize = overlay.BoundingRectangle;
        Assert.IsGreaterThan(10, beforeResize.Width);
        Assert.IsGreaterThan(10, beforeResize.Height);

        // Resize FIRST using TOP-LEFT handle (Editor_HandleBR is overlapped by bottom-right options/refresh buttons!)
        var tlHandle = session.FindByAutomationId("Editor_HandleTL_" + overlayIdSuffix, TimeSpan.FromSeconds(5));
        var handleRect = tlHandle.BoundingRectangle;
        var resizeStart = new Point(handleRect.Left + handleRect.Width / 2, handleRect.Top + handleRect.Height / 2);
        var resizeEnd = new Point(
            Math.Clamp(resizeStart.X + 120, canvasRect.Left + 30, canvasRect.Right - 30),
            Math.Clamp(resizeStart.Y + 80, canvasRect.Top + 30, canvasRect.Bottom - 30));
        // Nudge slightly inside handle before pressing down so WinUI3 hit-tests the 15x15 handle reliably
        DragBetweenPoints(session, resizeStart, resizeEnd, steps: 25, stepDelayMs: 20);

        var afterResize = session.FindByAutomationIdPrefix("Editor_ClipVisual_", TimeSpan.FromSeconds(10)).BoundingRectangle;
        if (Math.Abs(afterResize.Width - beforeResize.Width) <= 5 && Math.Abs(afterResize.Height - beforeResize.Height) <= 5)
        {
            session.CaptureScreenshot("editor_resize_no_change.png");
        }
        Assert.IsTrue(
            Math.Abs(afterResize.Width - beforeResize.Width) > 5 || Math.Abs(afterResize.Height - beforeResize.Height) > 5,
            $"Expected clip overlay to resize after handle drag. HandleRect={handleRect}, Start={resizeStart}, End={resizeEnd}, Before={beforeResize}, After={afterResize}");

        // Now drag the resized clip visual UP-LEFT (-50, -35) — top-left has free room after TL resize!
        var beforeMove = afterResize;
        var moveStart = new Point(beforeMove.Left + beforeMove.Width / 2, beforeMove.Top + beforeMove.Height / 2);
        var moveEnd = new Point(
            Math.Clamp(moveStart.X - 50, canvasRect.Left + 20, canvasRect.Right - 20),
            Math.Clamp(moveStart.Y - 35, canvasRect.Top + 20, canvasRect.Bottom - 20));
        DragBetweenPoints(session, moveStart, moveEnd);

        var afterMove = session.FindByAutomationIdPrefix("Editor_ClipVisual_", TimeSpan.FromSeconds(10)).BoundingRectangle;
        if (Math.Abs(afterMove.Left - beforeMove.Left) <= 5 && Math.Abs(afterMove.Top - beforeMove.Top) <= 5)
        {
            session.CaptureScreenshot("editor_move_no_change.png");
        }
        Assert.IsTrue(
            Math.Abs(afterMove.Left - beforeMove.Left) > 5 || Math.Abs(afterMove.Top - beforeMove.Top) > 5,
            $"Expected clip overlay to move after mouse drag. Before={beforeMove}, After={afterMove}");

        // Turn ON LockLayout via options panel and verify drag is blocked cleanly
        session.ClickByAutomationId("Editor_OptionsButton");
        Assert.IsNotNull(session.FindByAutomationId("Editor_CloseOptionsButton", TimeSpan.FromSeconds(10)));
        session.ToggleByAutomationId("Editor_LockLayoutSwitch", desiredState: true);
        session.ClickByAutomationId("Editor_CloseOptionsButton");

        var lockedRect = session.FindByAutomationIdPrefix("Editor_ClipVisual_", TimeSpan.FromSeconds(10)).BoundingRectangle;
        var lockedStart = new Point(lockedRect.Left + lockedRect.Width / 2, lockedRect.Top + lockedRect.Height / 2);
        DragBetweenPoints(session, lockedStart, new Point(lockedStart.X + 50, lockedStart.Y + 40));
        var afterLockedRect = session.FindByAutomationIdPrefix("Editor_ClipVisual_", TimeSpan.FromSeconds(10)).BoundingRectangle;
        Assert.AreEqual(lockedRect.Left, afterLockedRect.Left, 5, "Clip must not move when LockLayout is enabled.");
        Assert.AreEqual(lockedRect.Top, afterLockedRect.Top, 5, "Clip must not move when LockLayout is enabled.");

        // Restore LockLayout OFF
        session.ClickByAutomationId("Editor_OptionsButton");
        session.ToggleByAutomationId("Editor_LockLayoutSwitch", desiredState: false);
        session.ClickByAutomationId("Editor_CloseOptionsButton");

        Assert.IsFalse(session.HasExited);
    }

    [TestMethod]
    public void InteractableEditor_ZoomControlsAndReferenceLineOptions_WorkEndToEnd()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_Editor_ZoomRef");
        BringToForegroundAndMaximize(session);

        var zoomOut = session.FindByAutomationId("Editor_ZoomOutButton", TimeSpan.FromSeconds(10));
        var zoomIn = session.FindByAutomationId("Editor_ZoomInButton", TimeSpan.FromSeconds(10));

        // Zoom in twice via real clicks
        session.ClickElementCenter(zoomIn);
        session.ClickElementCenter(zoomIn);
        Thread.Sleep(200);
        Assert.IsTrue(zoomOut.IsEnabled, "ZoomOutButton should be enabled after zooming in.");

        // Zoom back out
        session.ClickElementCenter(zoomOut);
        session.ClickElementCenter(zoomOut);
        Thread.Sleep(200);

        // Toggle reference line and border options via real clicks
        session.ClickByAutomationId("Editor_OptionsButton");
        Assert.IsNotNull(session.FindByAutomationId("Editor_CloseOptionsButton", TimeSpan.FromSeconds(10)));

        session.ToggleByAutomationId("Editor_ShowReferenceLinesSwitch", desiredState: true);
        session.ToggleByAutomationId("Editor_ShowAllBordersSwitch", desiredState: true);
        session.ToggleByAutomationId("Editor_CheckerboardSwitch", desiredState: true);
        session.SetTextByAutomationId("Editor_RefLineThicknessEntry", "3.0");

        // Restore toggles cleanly
        session.ToggleByAutomationId("Editor_ShowAllBordersSwitch", desiredState: false);
        session.ToggleByAutomationId("Editor_CheckerboardSwitch", desiredState: false);
        session.ClickByAutomationId("Editor_CloseOptionsButton");

        // Verify canvas still responsive after option changes
        var canvas = session.FindByAutomationId("Editor_Canvas", TimeSpan.FromSeconds(10));
        Assert.IsGreaterThan(100, canvas.BoundingRectangle.Width);
        Assert.IsFalse(session.HasExited);
    }
}
