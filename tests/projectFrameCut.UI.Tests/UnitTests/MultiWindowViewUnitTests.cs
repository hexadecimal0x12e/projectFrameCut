using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;

namespace projectFrameCut.UI.Tests.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class MultiWindowViewUnitTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    private static MultiWindowView CreateSizedView(double width = 1200, double height = 800)
    {
        var view = new MultiWindowView
        {
            WidthRequest = width,
            HeightRequest = height,
        };
        ResizeView(view, width, height);
        return view;
    }

    private static void ResizeView(MultiWindowView view, double width, double height)
    {
        view.WidthRequest = width;
        view.HeightRequest = height;
        view.Frame = new Rect(0, 0, width, height);
    }

    private static MultiWindowItem CreateWindow(string title, double width = 400, double height = 300)
        => new()
        {
            Title = title,
            WidthRequest = width,
            HeightRequest = height,
            Content = new Label { Text = title }
        };

    [TestMethod]
    public void AddBringToFrontAndCloseWindow_RespectsCancelAndStrictMode()
    {
        var view = CreateSizedView();
        var added = new List<MultiWindowItem>();
        var closed = new List<MultiWindowItem>();
        view.WindowAdded += (_, w) => added.Add(w);
        view.WindowClosed += (_, w) => closed.Add(w);

        var w1 = CreateWindow("One");
        var w2 = CreateWindow("Two");
        view.AddWindow(w1);
        view.AddWindow(w2);

        Assert.AreEqual(2, view.Windows.Count);
        Assert.AreEqual(2, added.Count);

        view.BringToFront(w1);
        Assert.AreSame(w1, view.ActiveWindow);
        Assert.IsTrue(w1.ZIndex > w2.ZIndex);

        view.BringToFront(w2);
        Assert.AreSame(w2, view.ActiveWindow);
        Assert.IsTrue(w2.ZIndex > w1.ZIndex);

        bool cancelOnce = true;
        w2.CloseClicked += (_, e) =>
        {
            if (cancelOnce)
            {
                e.Cancel = true;
                cancelOnce = false;
            }
        };

        // MultiWindowItem.Close(force: false) honors CloseEventArgs.Cancel.
        w2.Close(force: false);
        Assert.HasCount(2, view.Windows, "CloseEventArgs.Cancel = true must prevent closing via MultiWindowItem.Close.");

        view.CloseWindow(w2, force: false);
        Assert.HasCount(1, view.Windows);
        Assert.HasCount(1, closed);
        Assert.AreSame(w2, closed[0]);

        var orphan = CreateWindow("Orphan");
        var prevStrict = MultiWindowView.StrictMode;
        try
        {
            MultiWindowView.StrictMode = true;
            Assert.ThrowsExactly<InvalidOperationException>(() => view.ActiveWindow = orphan);

            MultiWindowView.StrictMode = false;
            view.ActiveWindow = orphan;
            Assert.AreEqual(2, view.Windows.Count);
            Assert.AreSame(orphan, view.ActiveWindow);
        }
        finally
        {
            MultiWindowView.StrictMode = prevStrict;
        }
    }

    [TestMethod]
    public void SnapWindow_AllZones_PositionsAndSizesCorrectly()
    {
        var view = CreateSizedView(1000, 800);
        var w = CreateWindow("Snap");
        view.AddWindow(w);

        Assert.IsFalse(view.SnapWindow(w, WindowSnapZone.None));
        Assert.IsFalse(view.SnapWindow(CreateWindow("Outside"), WindowSnapZone.LeftHalf));

        var cases = new (WindowSnapZone Zone, Rect Expected)[]
        {
            (WindowSnapZone.LeftHalf, new Rect(0, 0, 500, 800)),
            (WindowSnapZone.RightHalf, new Rect(500, 0, 500, 800)),
            (WindowSnapZone.TopHalf, new Rect(0, 0, 1000, 400)),
            (WindowSnapZone.BottomHalf, new Rect(0, 400, 1000, 400)),
            (WindowSnapZone.TopLeftQuarter, new Rect(0, 0, 500, 400)),
            (WindowSnapZone.TopRightQuarter, new Rect(500, 0, 500, 400)),
            (WindowSnapZone.BottomLeftQuarter, new Rect(0, 400, 500, 400)),
            (WindowSnapZone.BottomRightQuarter, new Rect(500, 400, 500, 400)),
            (WindowSnapZone.Full, new Rect(0, 0, 1000, 800)),
        };

        foreach (var (zone, expected) in cases)
        {
            Assert.IsTrue(view.SnapWindow(w, zone), $"Expected snap for {zone}.");
            Assert.AreEqual(zone, view.GetSnapZone(w));
            Assert.AreEqual(expected.X, w.TranslationX, 0.5, $"X mismatch for {zone}");
            Assert.AreEqual(expected.Y, w.TranslationY, 0.5, $"Y mismatch for {zone}");
            Assert.AreEqual(expected.Width, w.WidthRequest, 0.5, $"Width mismatch for {zone}");
            Assert.AreEqual(expected.Height, w.HeightRequest, 0.5, $"Height mismatch for {zone}");
        }
    }

    [TestMethod]
    public void SnapWindowToRelativeBounds_ValidatesAndReappliesOnResize()
    {
        var view = CreateSizedView(1000, 500);
        var w = CreateWindow("Relative");
        view.AddWindow(w);

        Assert.IsFalse(view.SnapWindowToRelativeBounds(w, new Rect(-0.1, 0, 0.5, 0.5)));
        Assert.IsFalse(view.SnapWindowToRelativeBounds(w, new Rect(0, 0, 0, 0.5)));
        Assert.IsFalse(view.SnapWindowToRelativeBounds(w, new Rect(0.6, 0, 0.6, 0.5)));

        var normalized = new Rect(0.25, 0.1, 0.5, 0.6);
        Assert.IsTrue(view.SnapWindowToRelativeBounds(w, normalized));
        Assert.AreEqual(normalized, view.GetRelativeSnapBounds(w));
        Assert.AreEqual(250, w.TranslationX, 0.5);
        Assert.AreEqual(50, w.TranslationY, 0.5);
        Assert.AreEqual(500, w.WidthRequest, 0.5);
        Assert.AreEqual(300, w.HeightRequest, 0.5);

        ResizeView(view, 1600, 900);
        Assert.AreEqual(400, w.TranslationX, 0.5);
        Assert.AreEqual(90, w.TranslationY, 0.5);
        Assert.AreEqual(800, w.WidthRequest, 0.5);
        Assert.AreEqual(540, w.HeightRequest, 0.5);
    }

    [TestMethod]
    public void ArrangeWindows_AllModes_LayOutVisibleWindows()
    {
        var view = CreateSizedView(1200, 800);
        var w1 = CreateWindow("W1");
        var w2 = CreateWindow("W2");
        var w3 = CreateWindow("W3");
        view.AddWindow(w1);
        view.AddWindow(w2);
        view.AddWindow(w3);

        view.ArrangeWindows(WindowArrangeMode.Horizontal);
        Assert.IsTrue(w1.TranslationX < w2.TranslationX && w2.TranslationX < w3.TranslationX);
        Assert.AreEqual(w1.WidthRequest, w2.WidthRequest, 0.5);

        view.ArrangeWindows(WindowArrangeMode.Vertical);
        Assert.IsTrue(w1.TranslationY < w2.TranslationY && w2.TranslationY < w3.TranslationY);
        Assert.AreEqual(w1.HeightRequest, w2.HeightRequest, 0.5);

        view.ArrangeWindows(WindowArrangeMode.Cascade);
        Assert.IsTrue(w1.TranslationX < w2.TranslationX && w2.TranslationX < w3.TranslationX);
        Assert.IsTrue(w1.TranslationY < w2.TranslationY && w2.TranslationY < w3.TranslationY);

        view.ArrangeWindows(WindowArrangeMode.Grid);
        Assert.IsTrue(w1.TranslationX < w2.TranslationX);
        Assert.IsTrue(w3.TranslationY > w1.TranslationY);
    }

    [TestMethod]
    public void MinimizeMaximizeAndTaskbarModes_PreserveAndRestoreBounds()
    {
        var view = CreateSizedView(1200, 800);
        var w = CreateWindow("StateTest", 480, 320);
        w.TranslationX = 120;
        w.TranslationY = 90;
        view.AddWindow(w);

        view.TaskbarVisibility = TaskbarVisibilityMode.AlwaysVisible;
        Assert.IsTrue(view.IsTaskbarEnabled);

        w.Minimize();
        Assert.IsTrue(w.IsMinimized);
        Assert.IsFalse(w.IsVisible, "Minimizing with taskbar enabled should hide window.");

        view.TaskbarVisibility = TaskbarVisibilityMode.AlwaysHidden;
        Assert.IsFalse(view.IsTaskbarEnabled);
        Assert.IsTrue(w.IsVisible, "Switching taskbar to AlwaysHidden should restore minimized window.");
        Assert.IsFalse(w.IsMinimized);

        view.TaskbarVisibility = TaskbarVisibilityMode.Auto;
        w.Minimize();
        Assert.IsTrue(w.IsMinimized);
        Assert.IsFalse(w.IsVisible);
        w.Minimize();
        Assert.IsFalse(w.IsMinimized);
        Assert.IsTrue(w.IsVisible);
        Assert.AreEqual(320, w.HeightRequest, 0.5);

        w.Maximize();
        Assert.IsTrue(w.IsMaximized);
        Assert.AreEqual(0, w.TranslationX, 0.5);
        Assert.AreEqual(0, w.TranslationY, 0.5);
        Assert.AreEqual(LayoutOptions.Fill, w.HorizontalOptions);

        w.Maximize();
        Assert.IsFalse(w.IsMaximized);
        Assert.AreEqual(120, w.TranslationX, 0.5);
        Assert.AreEqual(90, w.TranslationY, 0.5);
        Assert.AreEqual(480, w.WidthRequest, 0.5);
        Assert.AreEqual(320, w.HeightRequest, 0.5);
    }

    [TestMethod]
    public void NavigationMinimumConstraintsPopupAndComparer_Work()
    {
        var w = CreateWindow("Nav", 300, 200);
        w.MinimumWindowWidth = 260;
        w.MinimumWindowHeight = 160;
        Assert.AreEqual(260, w.ConstrainWindowWidth(100), 0.1);
        Assert.AreEqual(160, w.ConstrainWindowHeight(50), 0.1);

        var initial = w.Content;
        var page2 = new Label { Text = "Page 2" };
        var page3 = new Label { Text = "Page 3" };
        int navEvents = 0;
        w.OnNavigate += (_, _) => navEvents++;

        Assert.IsFalse(w.CanGoBack);
        w.NavigateTo(page2);
        Assert.IsTrue(w.CanGoBack);
        Assert.AreSame(page2, w.Content);

        w.NavigateTo(page3);
        Assert.AreSame(page3, w.Content);

        w.GoBack();
        Assert.AreSame(page2, w.Content);
        Assert.IsTrue(w.CanGoBack);

        w.GoBack();
        Assert.AreSame(initial, w.Content);
        Assert.IsFalse(w.CanGoBack);
        Assert.AreEqual(4, navEvents);

        var popup = new MultiWindowItemPopup();
        int opened = 0, closed = 0, outside = 0;
        popup.Opened += (_, _) => opened++;
        popup.Closed += (_, _) => closed++;
        popup.DismissedByTappingOutside += (_, _) => outside++;
        Assert.IsTrue(popup.CanBeDismissedByTappingOutsideOfPopup);
        Assert.AreEqual(12d, popup.CornerRadius);
        popup.RaiseOpened();
        popup.RaiseDismissedByTappingOutside();
        popup.RaiseClosed();
        Assert.AreEqual(1, opened);
        Assert.AreEqual(1, outside);
        Assert.AreEqual(1, closed);

        var comparer = new MultiWindowItemComparer();
        var twin = new MultiWindowItem { WindowID = w.WindowID };
        var other = new MultiWindowItem();
        Assert.IsTrue(comparer.Equals(w, twin));
        Assert.AreEqual(comparer.GetHashCode(w), comparer.GetHashCode(twin));
        Assert.IsFalse(comparer.Equals(w, other));
    }
}
