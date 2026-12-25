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
public sealed class MultiWindowViewFlowTests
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

    private static AutomationElement[] FindVisibleByAutomationId(AppSession session, string automationId)
    {
        return session.MainWindow
            .FindAllDescendants(cf => cf.ByAutomationId(automationId))
            .Where(e =>
            {
                try
                {
                    var r = e.BoundingRectangle;
                    return !e.IsOffscreen && r.Width > 0 && r.Height > 0;
                }
                catch
                {
                    return false;
                }
            })
            .ToArray();
    }

    private static AutomationElement FindTopMostWindowTitleBar(AppSession session)
    {
        var titleBars = FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar");
        Assert.IsNotEmpty(titleBars, "Expected at least one visible MultiWindowItem_TitleBar in DraftPage workspace.");
        return titleBars[0];
    }

    [TestMethod]
    public void MultiWindowView_MaximizeRestoreMinimizeAndTaskbar_WorkWithRealClicks()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_MultiWindow_State");
        BringToForegroundAndMaximize(session);

        var root = session.FindByAutomationId("MultiWindowView_Root", TimeSpan.FromSeconds(15));
        var rootRect = root.BoundingRectangle;
        Assert.IsGreaterThan(200, rootRect.Width, "MultiWindowView_Root should have real layout width.");
        Assert.IsGreaterThan(200, rootRect.Height, "MultiWindowView_Root should have real layout height.");

        // 1. Minimize via real click on the leftmost visible Minimize button (unobstructed in tiled layout)
        var minButtons = FindVisibleByAutomationId(session, "MultiWindowItem_MinimizeButton")
            .OrderBy(b => b.BoundingRectangle.Left)
            .ToArray();
        Assert.IsNotEmpty(minButtons, "Expected visible Minimize buttons on workspace subwindows.");
        var countBeforeMin = minButtons.Length;
        session.ClickElementCenter(minButtons[0]);

        var minCountDecreased = Retry.WhileFalse(
            () => FindVisibleByAutomationId(session, "MultiWindowItem_MinimizeButton").Length < countBeforeMin,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(150)).Success;
        if (!minCountDecreased)
        {
            session.CaptureScreenshot("mw_minimize_no_change.png");
        }
        Assert.IsTrue(minCountDecreased, $"Expected visible Minimize buttons count to decrease from {countBeforeMin}.");

        var taskbarVisible = Retry.WhileFalse(
            () =>
            {
                var tb = session.TryFindByAutomationId("MultiWindowView_Taskbar", TimeSpan.FromMilliseconds(300));
                if (tb is null) return false;
                try { return !tb.IsOffscreen && tb.BoundingRectangle.Height > 0; } catch { return false; }
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(150)).Success;
        if (!taskbarVisible)
        {
            session.CaptureScreenshot("mw_taskbar_not_visible.png");
        }
        Assert.IsTrue(taskbarVisible, "Minimizing a window should make the taskbar visible.");

        // 2. Restore by clicking the first item inside TaskbarItemsContainer
        var taskbarItems = session.FindByAutomationId("MultiWindowView_TaskbarItems", TimeSpan.FromSeconds(5));
        var tbRect = taskbarItems.BoundingRectangle;
        var restoreClickPoint = new Point(tbRect.Left + 60, tbRect.Top + tbRect.Height / 2);
        SendMouseAbsolute(restoreClickPoint.X, restoreClickPoint.Y, MOUSEEVENTF_MOVE);
        Thread.Sleep(80);
        SendMouseAbsolute(restoreClickPoint.X, restoreClickPoint.Y, MOUSEEVENTF_LEFTDOWN);
        Thread.Sleep(60);
        SendMouseAbsolute(restoreClickPoint.X, restoreClickPoint.Y, MOUSEEVENTF_LEFTUP);
        Wait.UntilInputIsProcessed();

        var restoredMinCount = Retry.WhileFalse(
            () => FindVisibleByAutomationId(session, "MultiWindowItem_MinimizeButton").Length >= countBeforeMin,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(150)).Success;
        Assert.IsTrue(restoredMinCount, "Clicking taskbar item should restore the minimized window.");

        // 3. Maximize via real click on the leftmost window and verify its title bar widens significantly
        var maxButtons = FindVisibleByAutomationId(session, "MultiWindowItem_MaximizeButton");
        Assert.IsNotEmpty(maxButtons, "Expected visible Maximize buttons on workspace subwindows.");
        var maxBtn = maxButtons.OrderBy(b => b.BoundingRectangle.Left).First();
        var targetBarBefore = FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar")
            .OrderBy(t => Math.Abs(t.BoundingRectangle.Top - maxBtn.BoundingRectangle.Top) + Math.Abs(t.BoundingRectangle.Right - maxBtn.BoundingRectangle.Left))
            .First();
        var targetWidthBefore = targetBarBefore.BoundingRectangle.Width;

        session.ClickElementCenter(maxBtn);
        Thread.Sleep(400);
        var targetBarAfterMax = FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar")
            .OrderByDescending(t => t.BoundingRectangle.Width)
            .First();
        Assert.IsGreaterThan(targetWidthBefore + 200, targetBarAfterMax.BoundingRectangle.Width,
            $"Clicking Maximize should widen the target window significantly. Before={targetWidthBefore}, After={targetBarAfterMax.BoundingRectangle.Width}");

        Assert.IsFalse(session.HasExited);
    }

    [TestMethod]
    public void MultiWindowView_DragMoveAndLayoutPicker_WorkWithRealMouse()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_MultiWindow_Drag");
        BringToForegroundAndMaximize(session);

        var root = session.FindByAutomationId("MultiWindowView_Root", TimeSpan.FromSeconds(15));
        var rootRect = root.BoundingRectangle;

        // Pick a title bar and drag it diagonally inward
        var titleBar = FindTopMostWindowTitleBar(session);
        var startRect = titleBar.BoundingRectangle;
        var startCenter = new Point(startRect.Left + startRect.Width / 2, startRect.Top + startRect.Height / 2);
        var targetPoint = new Point(
            Math.Clamp(startCenter.X + 80, rootRect.Left + 60, rootRect.Right - 60),
            Math.Clamp(startCenter.Y + 60, rootRect.Top + 60, rootRect.Bottom - 80));

        DragBetweenPoints(session, startCenter, targetPoint);

        // Strictly assert the window actually moved
        var moved = Retry.WhileFalse(
            () =>
            {
                var r = titleBar.BoundingRectangle;
                return Math.Abs(r.Left - startRect.Left) > 10 || Math.Abs(r.Top - startRect.Top) > 10;
            },
            TimeSpan.FromSeconds(3),
            TimeSpan.FromMilliseconds(100)).Success;
        if (!moved)
        {
            session.CaptureScreenshot("mw_drag_no_change.png");
        }
        Assert.IsTrue(moved, $"Expected window title bar to actually move after drag. Start={startRect}, After={titleBar.BoundingRectangle}");

        // Drag a window title bar to the top-center of MultiWindowView_Root to trigger Layout Picker
        var afterBars = FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar");
        var barForPicker = afterBars[0];
        var pickerStart = new Point(
            barForPicker.BoundingRectangle.Left + barForPicker.BoundingRectangle.Width / 2,
            barForPicker.BoundingRectangle.Top + barForPicker.BoundingRectangle.Height / 2);
        var topCenter = new Point(rootRect.Left + rootRect.Width / 2, rootRect.Top + 3);
        DragBetweenPoints(session, pickerStart, topCenter, steps: 20, stepDelayMs: 25);

        // If layout picker opened, verify cancel button dismisses it cleanly
        var cancelBtn = session.TryFindByAutomationId("MultiWindowView_LayoutPickerCancelButton", TimeSpan.FromSeconds(3));
        if (cancelBtn is not null)
        {
            session.ClickElementCenter(cancelBtn);
            session.WaitUntilGoneByAutomationId("MultiWindowView_LayoutPickerCancelButton", TimeSpan.FromSeconds(5));
        }

        // Verify left-edge snap gesture does not crash or corrupt workspace
        var barForSnap = FindTopMostWindowTitleBar(session);
        var snapStart = new Point(
            barForSnap.BoundingRectangle.Left + barForSnap.BoundingRectangle.Width / 2,
            barForSnap.BoundingRectangle.Top + barForSnap.BoundingRectangle.Height / 2);
        var leftEdge = new Point(rootRect.Left + 2, rootRect.Top + rootRect.Height / 2);
        DragBetweenPoints(session, snapStart, leftEdge, steps: 18, stepDelayMs: 20);

        Assert.IsNotEmpty(FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar"));
        Assert.IsFalse(session.HasExited);
    }

    [TestMethod]
    public void MultiWindowView_ResizeHandleDrag_KeepsWindowInteractive()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_MultiWindow_Resize");
        BringToForegroundAndMaximize(session);

        var root = session.FindByAutomationId("MultiWindowView_Root", TimeSpan.FromSeconds(15));
        var rootRect = root.BoundingRectangle;

        var rightHandles = FindVisibleByAutomationId(session, "MultiWindowItem_ResizeRight");
        Assert.IsNotEmpty(rightHandles, "Expected visible MultiWindowItem_ResizeRight handle.");
        var handle = rightHandles[0];
        var beforeRect = handle.BoundingRectangle;

        var start = new Point(beforeRect.Left + beforeRect.Width / 2, beforeRect.Top + beforeRect.Height / 2);
        var end = new Point(Math.Min(rootRect.Right - 20, start.X + 60), start.Y);
        DragBetweenPoints(session, start, end);

        var resized = Retry.WhileFalse(
            () => Math.Abs(handle.BoundingRectangle.Left - beforeRect.Left) > 10,
            TimeSpan.FromSeconds(3),
            TimeSpan.FromMilliseconds(100)).Success;
        if (!resized)
        {
            session.CaptureScreenshot("mw_resize_no_change.png");
        }
        Assert.IsTrue(resized, $"Expected right resize handle to move after drag. Before={beforeRect}, After={handle.BoundingRectangle}");
        Assert.IsFalse(session.HasExited);
        Assert.IsNotEmpty(FindVisibleByAutomationId(session, "MultiWindowItem_TitleBar"));
    }
}
