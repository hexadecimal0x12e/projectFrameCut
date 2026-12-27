using System.Drawing;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using Point = System.Drawing.Point;
using Window = FlaUI.Core.AutomationElements.Window;

namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class EffectPickerScrollFlowTests
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

    private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);
    private const int DpiAwarenessPerMonitorAware = 2;

    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;
    private const int SwMaximize = 3;

    private static double GetDpiScale(AppSession session)
    {
        try
        {
            var hwnd = session.MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
            if (hwnd != IntPtr.Zero)
            {
                var dpi = GetDpiForWindow(hwnd);
                if (dpi >= 96) return dpi / 96.0;
            }
        }
        catch { }
        return 1.0;
    }

    private static bool IsThreadPerMonitorDpiAware(out int awareness)
    {
        try
        {
            awareness = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
            return awareness == DpiAwarenessPerMonitorAware;
        }
        catch
        {
            awareness = -1;
            return false;
        }
    }

    private static int ScalePx(int px, double scale) => Math.Max(1, (int)Math.Round(px * scale));

    private static Rectangle ScaleRect(Rectangle r, double scale) => new(
        (int)Math.Round(r.X * scale),
        (int)Math.Round(r.Y * scale),
        Math.Max(1, (int)Math.Round(r.Width * scale)),
        Math.Max(1, (int)Math.Round(r.Height * scale)));

    private static void BringToForegroundAndMaximize(AppSession session)
    {
        var hwnd = session.MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, SwMaximize);
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
            SetForegroundWindow(hwnd);
        }
        session.MainWindow.Focus();
        Wait.UntilInputIsProcessed();
        Thread.Sleep(400);
    }

    private static void ClearTopMost(AppSession session)
    {
        try
        {
            var hwnd = session.MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
        }
        catch { }
    }

    [TestMethod]
    public void DraftEffectBindingView_AddEffectSidebar_ClickingCardCenter_SelectsAndPreservesScrollPosition()
    {
        // Best-effort: opt into Per-Monitor V2 DPI awareness so UIA, mouse input, and Capture all use physical pixels.
        bool setDpiOk = false;
        try { setDpiOk = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2); } catch { }
        bool isPmAware = IsThreadPerMonitorDpiAware(out int awareness);
        Console.WriteLine($"[EffectPickerScroll] SetProcessDpiAwarenessContext={setDpiOk}, ThreadDpiAwareness={awareness} (isPM={isPmAware})");

        var ppZh = global::ISimpleLocalizerBase_PropertyPanel.GetMapping()["zh-CN"];
        var effectBindButtonText = ppZh.EffectBind_Title;

        using var session = AppSession.Launch();
        try
        {
            BringToForegroundAndMaximize(session);
            RunCardCenterSelectionTest(session, effectBindButtonText);
        }
        finally
        {
            ClearTopMost(session);
        }
    }

    private static void RunCardCenterSelectionTest(AppSession session, string effectBindButtonText)
    {
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_EffectPickerScroll");

        var clipElement = DraftUiTestHelpers.AddEmptyVideoClipOnTrack0(session);
        session.ClickElementCenter(clipElement);
        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_TabView", TimeSpan.FromSeconds(10)));

        session.ClickByAutomationId("ClipInfo_TabView_Tab_effect_Label", TimeSpan.FromSeconds(10));
        var openBindButton = session.FindElementByNameInApp(effectBindButtonText, TimeSpan.FromSeconds(15));
        Assert.IsNotNull(openBindButton, $"Expected button '{effectBindButtonText}' in effect tab.");
        session.ActivateElement(openBindButton);

        // Wait for DraftEffectBindingView to open and find its "添加效果" tab Button (NOT the Label in ClipInfo_TabView).
        AutomationElement? addEffectTab = null;
        Retry.WhileFalse(() =>
        {
            var buttons = session.MainWindow.FindAllDescendants(cf =>
                cf.ByControlType(ControlType.Button).And(cf.ByName("添加效果")));
            if (buttons.Length > 0)
            {
                addEffectTab = buttons.OrderByDescending(b => b.BoundingRectangle.Left).First();
                return true;
            }
            return false;
        }, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250));

        Assert.IsNotNull(addEffectTab, "Expected '添加效果' tab button in DraftEffectBindingView.");
        Console.WriteLine($"[EffectPickerScroll] Clicking tab button: AutoId='{SafeAutoId(addEffectTab)}', Rect={addEffectTab.BoundingRectangle}");
        session.ActivateElement(addEffectTab);

        // Wait for AddEffectsScrollView to become visible, populated, and vertically scrollable.
        AutomationElement? scrollViewer = null;
        Retry.WhileFalse(() =>
        {
            scrollViewer = FindAddEffectsScrollViewer(session.MainWindow);
            return scrollViewer is not null;
        }, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(300));

        if (scrollViewer is null)
        {
            DumpScrollableCandidates(session.MainWindow);
            Assert.Fail("Expected vertically scrollable ScrollViewer in Add Effect sidebar.");
        }

        BringToForegroundAndMaximize(session);
        scrollViewer = FindAddEffectsScrollViewer(session.MainWindow)
            ?? throw new InvalidOperationException("AddEffectsScrollView disappeared after maximizing window.");

        var scrollPattern = scrollViewer.Patterns.Scroll.Pattern;
        var rect = scrollViewer.BoundingRectangle;
        Console.WriteLine($"[EffectPickerScroll] Target ScrollViewer: Rect={rect}, ViewSize={scrollPattern.VerticalViewSize.Value:F2}");

        // Scroll down using real mouse wheel input (matches user behavior).
        var center = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        Mouse.MoveTo(center);
        Thread.Sleep(150);
        for (int i = 0; i < 8 && scrollPattern.VerticalScrollPercent.Value < 45.0; i++)
        {
            Mouse.Scroll(-3);
            Thread.Sleep(80);
        }
        Wait.UntilInputIsProcessed();
        WaitUntilScrollStable(scrollPattern);

        if (scrollPattern.VerticalScrollPercent.Value < 10.0)
        {
            for (int i = 0; i < 5 && scrollPattern.VerticalScrollPercent.Value < 40.0; i++)
            {
                scrollPattern.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);
                Thread.Sleep(150);
            }
            Wait.UntilInputIsProcessed();
            WaitUntilScrollStable(scrollPattern);
        }

        double beforeClick = scrollPattern.VerticalScrollPercent.Value;
        double dpiScale = GetDpiScale(session);
        bool isPmAware = IsThreadPerMonitorDpiAware(out int awareness);
        double uiaScale = isPmAware ? dpiScale : 1.0;
        double captureScale = isPmAware ? 1.0 : dpiScale;
        // Re-check viewport rect (do NOT let UIA unclipped content height exceed the window).
        var svRect = scrollViewer.BoundingRectangle;
        var winRect = session.MainWindow.BoundingRectangle;
        var viewportRect = Rectangle.Intersect(svRect, winRect);
        if (viewportRect.IsEmpty || viewportRect.Height > winRect.Height)
            viewportRect = Rectangle.Intersect(rect, winRect);
        if (viewportRect.IsEmpty)
            viewportRect = rect;
        // Clamp to the actual sidebar top (svRect.Top can go negative when scrolled).
        if (viewportRect.Top < rect.Top)
        {
            int bottom = viewportRect.Bottom;
            viewportRect = new Rectangle(rect.Left, rect.Top, rect.Width, Math.Max(1, bottom - rect.Top));
        }
        var captureRect = ScaleRect(viewportRect, captureScale);
        Console.WriteLine($"[EffectPickerScroll] dpiScale={dpiScale:F2}, awareness={awareness}, uiaScale={uiaScale:F2}, captureScale={captureScale:F2}, ViewportRect={viewportRect}, CaptureRect={captureRect}, svRect={svRect}, winRect={winRect}");
        Assert.IsGreaterThan(10.0, beforeClick, $"Expected ScrollViewer to be scrolled down before clicking. Actual={beforeClick}");

        // Pick a bottom card label with enough space above it inside the viewport so the ENTIRE card is visible.
        var cardTextBefore = FindFullyVisibleCardLabel(
            scrollViewer,
            viewportRect,
            minTopOffset: ScalePx(210, uiaScale),
            minBottomOffset: ScalePx(40, uiaScale));
        Assert.IsNotNull(cardTextBefore, "Expected a fully visible card inside the scrolled Add Effect viewport.");
        var labelRect = cardTextBefore.BoundingRectangle;
        var cardCenterPoint = new Point(
            viewportRect.Left + Math.Min(ScalePx(121, uiaScale), viewportRect.Width / 2),
            Math.Clamp(labelRect.Bottom - ScalePx(72, uiaScale), viewportRect.Top + ScalePx(30, uiaScale), viewportRect.Bottom - ScalePx(30, uiaScale)));

        // Move onto card center first and capture baseline (hover state, before clicking).
        Mouse.MoveTo(cardCenterPoint);
        Thread.Sleep(250);

        int blueBefore = CountSelectionBluePixels(captureRect, out var beforePath, "effect-picker-before.png");
        Console.WriteLine($"[EffectPickerScroll] Before click: V%={beforeClick:F2}, CardLabel='{SafeName(cardTextBefore)}', LabelRect={labelRect}, ClickPt={cardCenterPoint}, BluePixels={blueBefore}, Focused='{DescribeFocused(session)}', Screenshot={beforePath}");

        // Click the exact center of the card to select it (DodgerBlue border should appear).
        Mouse.Click(cardCenterPoint);
        Wait.UntilInputIsProcessed();
        Thread.Sleep(600);

        double afterFirstClick = scrollPattern.VerticalScrollPercent.Value;
        int blueAfterFirst = CountSelectionBluePixels(captureRect, out var after1Path, "effect-picker-after1.png");
        var afterFirstFocused = DescribeFocused(session);
        Console.WriteLine($"[EffectPickerScroll] After 1st click: V%={afterFirstClick:F2}, CardLabelTop={cardTextBefore.BoundingRectangle.Top}, BluePixels={blueAfterFirst}, Focused='{afterFirstFocused}', Screenshot={after1Path}");

        Assert.AreEqual(beforeClick, afterFirstClick, 2.0,
            $"Scroll position jumped after clicking card center: before={beforeClick:F2}%, after={afterFirstClick:F2}%. Focused={afterFirstFocused}");
        Assert.IsGreaterThan(blueBefore + 50, blueAfterFirst,
            $"Expected clicking card center ({cardCenterPoint}, labelRect={labelRect}) to select the card and show the DodgerBlue border. BluePixels before={blueBefore}, after={blueAfterFirst}. Screenshot={after1Path}");
        Assert.DoesNotContain("搜索效果名称", afterFirstFocused,
            $"Focus unexpectedly jumped to the search box after first click: {afterFirstFocused}");

        // Click a second card center further down and confirm scroll stays preserved and blue border remains.
        var secondLabel = FindSecondVisibleCardLabel(scrollViewer, viewportRect, labelRect, uiaScale);
        Assert.IsNotNull(secondLabel, "Expected a second fully visible card inside the viewport to verify re-selection.");
        var secondLabelRect = secondLabel.BoundingRectangle;
        var secondCenter = new Point(
            viewportRect.Left + Math.Min(ScalePx(121, uiaScale), viewportRect.Width / 2),
            Math.Clamp(secondLabelRect.Bottom - ScalePx(72, uiaScale), viewportRect.Top + ScalePx(30, uiaScale), viewportRect.Bottom - ScalePx(30, uiaScale)));

        Mouse.MoveTo(secondCenter);
        Thread.Sleep(200);
        Mouse.Click(secondCenter);
        Wait.UntilInputIsProcessed();
        Thread.Sleep(600);

        double afterSecondClick = scrollPattern.VerticalScrollPercent.Value;
        int blueAfterSecond = CountSelectionBluePixels(captureRect, out var after2Path, "effect-picker-after2.png");
        var afterSecondFocused = DescribeFocused(session);
        Console.WriteLine($"[EffectPickerScroll] After 2nd click: V%={afterSecondClick:F2}, SecondLabel='{SafeName(secondLabel)}', ClickPt={secondCenter}, BluePixels={blueAfterSecond}, Focused='{afterSecondFocused}', Screenshot={after2Path}");

        Assert.AreEqual(beforeClick, afterSecondClick, 2.0,
            $"Scroll position jumped after second card click: before={beforeClick:F2}%, after={afterSecondClick:F2}%. Focused={afterSecondFocused}");
        Assert.IsGreaterThan(50, blueAfterSecond,
            $"Expected second card to show the DodgerBlue selection border. BluePixels={blueAfterSecond}. Screenshot={after2Path}");
        Assert.DoesNotContain("搜索效果名称", afterSecondFocused,
            $"Focus unexpectedly jumped to the search box after second click: {afterSecondFocused}");
    }

    private static void WaitUntilScrollStable(FlaUI.Core.Patterns.IScrollPattern scrollPattern)
    {
        double last = scrollPattern.VerticalScrollPercent.Value;
        int stableCount = 0;
        for (int i = 0; i < 15 && stableCount < 3; i++)
        {
            Thread.Sleep(120);
            double current = scrollPattern.VerticalScrollPercent.Value;
            if (Math.Abs(current - last) < 0.05) stableCount++;
            else stableCount = 0;
            last = current;
        }
    }

    private static int CountSelectionBluePixels(Rectangle viewportRect, out string screenshotPath, string fileName)
    {
        screenshotPath = Path.Combine(Path.GetTempPath(), fileName);
        using var capture = Capture.Rectangle(viewportRect);
        var bmp = capture.Bitmap;
        bmp.Save(screenshotPath);
        int count = 0;
        // DodgerBlue is #1E90FF (R=30, G=144, B=255). Allow slight anti-aliasing / compositing tolerance.
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.R < 85 && c.G >= 100 && c.G <= 185 && c.B >= 200)
                    count++;
            }
        }
        return count;
    }

    private static AutomationElement? FindFullyVisibleCardLabel(AutomationElement scrollViewer, Rectangle rect, int minTopOffset, int minBottomOffset)
    {
        var labels = scrollViewer.FindAllDescendants(cf => cf.ByControlType(ControlType.Text));
        foreach (var label in labels)
        {
            try
            {
                if (label.IsOffscreen) continue;
                var lr = label.BoundingRectangle;
                if (lr.Width <= 0 || lr.Height <= 0) continue;
                if (lr.Top >= rect.Top + minTopOffset && lr.Bottom <= rect.Bottom - minBottomOffset)
                    return label;
            }
            catch { }
        }
        return null;
    }

    private static AutomationElement? FindSecondVisibleCardLabel(AutomationElement scrollViewer, Rectangle rect, Rectangle firstLabelRect, double uiaScale)
    {
        int minGap = ScalePx(120, uiaScale);
        int minBottom = ScalePx(20, uiaScale);
        var labels = scrollViewer.FindAllDescendants(cf => cf.ByControlType(ControlType.Text));
        foreach (var label in labels)
        {
            try
            {
                if (label.IsOffscreen) continue;
                var lr = label.BoundingRectangle;
                if (lr.Width <= 0 || lr.Height <= 0) continue;
                if (lr.Top >= firstLabelRect.Bottom + minGap && lr.Bottom <= rect.Bottom - minBottom)
                    return label;
            }
            catch { }
        }
        return null;
    }

    private static string SafeName(AutomationElement? el)
        => el is null ? "<null>" : el.Properties.Name.ValueOrDefault ?? "";

    private static string SafeAutoId(AutomationElement? el)
        => el is null ? "<null>" : el.Properties.AutomationId.ValueOrDefault ?? "";

    private static string DescribeFocused(AppSession session)
    {
        try
        {
            var focused = session.Automation.FocusedElement();
            if (focused is null) return "<null>";
            return $"{focused.Properties.ControlType.ValueOrDefault} Name='{SafeName(focused)}' AutoId='{SafeAutoId(focused)}' Rect={focused.BoundingRectangle}";
        }
        catch (Exception ex)
        {
            return $"<err:{ex.GetType().Name}>";
        }
    }

    private static AutomationElement? FindAddEffectsScrollViewer(Window mainWindow)
    {
        var candidates = mainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Pane));
        AutomationElement? best = null;
        foreach (var el in candidates)
        {
            try
            {
                if (!el.Patterns.Scroll.IsSupported) continue;
                var sp = el.Patterns.Scroll.Pattern;
                if (!sp.VerticallyScrollable.Value) continue;
                var rect = el.BoundingRectangle;
                if (rect.Width < 150 || rect.Height < 200) continue;
                var hasCombo = el.FindFirstDescendant(cf => cf.ByControlType(ControlType.ComboBox)) is not null;
                if (!hasCombo) continue;
                if (best is null || rect.Left > best.BoundingRectangle.Left)
                    best = el;
            }
            catch { }
        }
        return best;
    }

    private static void DumpScrollableCandidates(Window mainWindow)
    {
        var candidates = mainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Pane));
        foreach (var el in candidates)
        {
            try
            {
                if (!el.Patterns.Scroll.IsSupported) continue;
                var sp = el.Patterns.Scroll.Pattern;
                var rect = el.BoundingRectangle;
                var hasCombo = el.FindFirstDescendant(cf => cf.ByControlType(ControlType.ComboBox)) is not null;
                Console.WriteLine($"[EffectPickerScroll] Pane: Rect={rect}, VScroll={sp.VerticallyScrollable.Value}, V%={sp.VerticalScrollPercent.Value:F1}, ViewSize={sp.VerticalViewSize.Value:F1}, HasCombo={hasCombo}");
            }
            catch { }
        }
    }
}
