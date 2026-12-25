using System.Reflection;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;

namespace projectFrameCut.UI.Tests.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class MultiWindowViewInteractiveUnitTests
{
    private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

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

    private static void InvokePrivate(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, NonPublicInstance)
            ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        method.Invoke(target, args);
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, NonPublicInstance)
            ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        return (T)field.GetValue(target)!;
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, NonPublicInstance)
            ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        field.SetValue(target, value);
    }

    private static T GetTemplateChild<T>(MultiWindowItem item, string name) where T : class
    {
        var method = typeof(MultiWindowItem).GetMethod("GetTemplateChild", NonPublicInstance)
            ?? throw new MissingMethodException(nameof(MultiWindowItem), "GetTemplateChild");
        return method.Invoke(item, [name]) as T
            ?? throw new InvalidOperationException($"Template child '{name}' not found or not {typeof(T).Name}.");
    }

    private static void SendTitleBarPan(MultiWindowItem item, GestureStatus status, double totalX = 0, double totalY = 0)
        => InvokePrivate(item, "OnTitleBarPanUpdated", item, new PanUpdatedEventArgs(status, 1, totalX, totalY));

    private static void SendResizePan(MultiWindowItem item, string handlerName, GestureStatus status, double totalX = 0, double totalY = 0)
        => InvokePrivate(item, handlerName, item, new PanUpdatedEventArgs(status, 1, totalX, totalY));

    private static WindowBoundsChangedEventArgs MakeBoundsArgs(
        MultiWindowItem item,
        double pointerX,
        double pointerY,
        double dragDistance = 50,
        bool isCanceled = false)
        => new(item.TranslationX, item.TranslationY, item.WidthRequest, item.HeightRequest, pointerX, pointerY, dragDistance, isCanceled);

    private static void SimulateDrag(MultiWindowView view, MultiWindowItem item, double pointerX, double pointerY, double dragDistance = 50, bool isCanceled = false)
    {
        var startArgs = MakeBoundsArgs(item, pointerX, pointerY, 0, false);
        InvokePrivate(view, "OnItemDragStarted", item, startArgs);
        var dragArgs = MakeBoundsArgs(item, pointerX, pointerY, dragDistance, false);
        InvokePrivate(view, "OnItemDragging", item, dragArgs);
        var endArgs = MakeBoundsArgs(item, pointerX, pointerY, dragDistance, isCanceled);
        InvokePrivate(view, "OnItemDragCompleted", item, endArgs);
    }

    #region Title Bar Drag Mechanics

    [TestMethod]
    public void TitleBarDrag_IncrementalClampAndImmediateReversal_Works()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 700);
        var w = CreateWindow("Drag", 300, 200);
        w.TranslationX = 100;
        w.TranslationY = 100;
        view.AddWindow(w);

        var started = 0;
        var dragging = 0;
        var completed = 0;
        w.DragStarted += (_, _) => started++;
        w.Dragging += (_, _) => dragging++;
        w.DragCompleted += (_, _) => completed++;

        SendTitleBarPan(w, GestureStatus.Started);
        SendTitleBarPan(w, GestureStatus.Running, totalX: 50, totalY: 40);
        Assert.AreEqual(150, w.TranslationX, 0.5);
        Assert.AreEqual(140, w.TranslationY, 0.5);

        // Push far beyond right edge (maxX = 1000 - 300 = 700)
        SendTitleBarPan(w, GestureStatus.Running, totalX: 900, totalY: 40);
        Assert.AreEqual(700, w.TranslationX, 0.5, "Window must clamp to right boundary.");

        // Reversing by -20 from accumulated 900 must move left immediately (700 - 20 = 680)
        SendTitleBarPan(w, GestureStatus.Running, totalX: 880, totalY: 40);
        Assert.AreEqual(680, w.TranslationX, 0.5, "Reversing away from boundary must respond immediately.");

        SendTitleBarPan(w, GestureStatus.Completed, totalX: 880, totalY: 40);
        Assert.AreEqual(1, started);
        Assert.AreEqual(3, dragging);
        Assert.AreEqual(1, completed);
    });

    [TestMethod]
    public void TitleBarDrag_Disabled_IgnoresPan()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 700);
        var w = CreateWindow("Locked", 300, 200);
        w.TranslationX = 120;
        w.TranslationY = 80;
        w.IsDraggable = false;
        view.AddWindow(w);

        SendTitleBarPan(w, GestureStatus.Started);
        SendTitleBarPan(w, GestureStatus.Running, totalX: 200, totalY: 150);
        SendTitleBarPan(w, GestureStatus.Completed, totalX: 200, totalY: 150);

        Assert.AreEqual(120, w.TranslationX, 0.5);
        Assert.AreEqual(80, w.TranslationY, 0.5);
    });

    [TestMethod]
    public void TitleBarDrag_FromSnappedAndMaximized_RestoresFloatingBounds()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 700);
        var w = CreateWindow("RestoreDrag", 360, 240);
        w.TranslationX = 80;
        w.TranslationY = 60;
        view.AddWindow(w);

        Assert.IsTrue(view.SnapWindow(w, WindowSnapZone.BottomHalf));
        Assert.AreEqual(WindowSnapZone.BottomHalf, view.GetSnapZone(w));
        Assert.IsTrue(w.PreSnapBounds.HasValue);

        SendTitleBarPan(w, GestureStatus.Started);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w), "Dragging a snapped window must clear snap state.");
        Assert.IsFalse(w.PreSnapBounds.HasValue);
        Assert.AreEqual(360, w.WidthRequest, 0.5);
        Assert.AreEqual(240, w.HeightRequest, 0.5);
        Assert.IsLessThanOrEqualTo(700.5, w.TranslationY + w.HeightRequest, "Restored window must fit inside parent height.");
        SendTitleBarPan(w, GestureStatus.Completed);

        // Maximized restore on drag
        w.Maximize();
        Assert.IsTrue(w.IsMaximized);
        SendTitleBarPan(w, GestureStatus.Started);
        Assert.IsFalse(w.IsMaximized, "Dragging a maximized window must unmaximize it.");
        Assert.AreEqual(360, w.WidthRequest, 0.5);
        Assert.AreEqual(240, w.HeightRequest, 0.5);
        SendTitleBarPan(w, GestureStatus.Canceled);
    });

    #endregion

    #region All 8 Resize Handles

    [TestMethod]
    public void ResizeHandles_AllEightDirections_EnforceBoundsAndMinimums()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 700);
        view.TaskbarVisibility = TaskbarVisibilityMode.AlwaysVisible;
        view.TaskbarHeight = 40; // effective height = 660

        var w = CreateWindow("Resize", 400, 300);
        w.MinimumWindowWidth = 240;
        w.MinimumWindowHeight = 140;
        w.TranslationX = 200;
        w.TranslationY = 150;
        view.AddWindow(w);

        // Right
        SendResizePan(w, "OnResizeRight", GestureStatus.Started);
        SendResizePan(w, "OnResizeRight", GestureStatus.Running, totalX: 100);
        Assert.AreEqual(500, w.WidthRequest, 0.5);
        // Clamp right to container width (maxWidth = 1000 - 200 = 800)
        SendResizePan(w, "OnResizeRight", GestureStatus.Running, totalX: 900);
        Assert.AreEqual(800, w.WidthRequest, 0.5);
        // Min width
        SendResizePan(w, "OnResizeRight", GestureStatus.Running, totalX: -500);
        Assert.AreEqual(240, w.WidthRequest, 0.5);

        // Bottom (clamped to effective height 660 with taskbar)
        w.WidthRequest = 400;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeBottom", GestureStatus.Started);
        SendResizePan(w, "OnResizeBottom", GestureStatus.Running, totalY: 500);
        Assert.AreEqual(510, w.HeightRequest, 0.5, "Bottom resize must stop at taskbar top (660 - 150 = 510).");
        SendResizePan(w, "OnResizeBottom", GestureStatus.Running, totalY: -300);
        Assert.AreEqual(140, w.HeightRequest, 0.5);

        // Left
        w.TranslationX = 200;
        w.WidthRequest = 400;
        SendResizePan(w, "OnResizeLeft", GestureStatus.Started);
        SendResizePan(w, "OnResizeLeft", GestureStatus.Running, totalX: -50);
        Assert.AreEqual(150, w.TranslationX, 0.5);
        Assert.AreEqual(450, w.WidthRequest, 0.5);
        SendResizePan(w, "OnResizeLeft", GestureStatus.Running, totalX: 300);
        Assert.AreEqual(240, w.WidthRequest, 0.5);
        Assert.AreEqual(360, w.TranslationX, 0.5);

        // Top
        w.TranslationY = 150;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeTop", GestureStatus.Started);
        SendResizePan(w, "OnResizeTop", GestureStatus.Running, totalY: -200);
        Assert.AreEqual(0, w.TranslationY, 0.5);
        Assert.AreEqual(450, w.HeightRequest, 0.5);

        // TopLeft corner
        w.TranslationX = 200;
        w.TranslationY = 150;
        w.WidthRequest = 400;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeTopLeft", GestureStatus.Started);
        SendResizePan(w, "OnResizeTopLeft", GestureStatus.Running, totalX: -40, totalY: -30);
        Assert.AreEqual(160, w.TranslationX, 0.5);
        Assert.AreEqual(120, w.TranslationY, 0.5);
        Assert.AreEqual(440, w.WidthRequest, 0.5);
        Assert.AreEqual(330, w.HeightRequest, 0.5);

        // TopRight corner
        w.TranslationX = 200;
        w.TranslationY = 150;
        w.WidthRequest = 400;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeTopRight", GestureStatus.Started);
        SendResizePan(w, "OnResizeTopRight", GestureStatus.Running, totalX: 60, totalY: -20);
        Assert.AreEqual(200, w.TranslationX, 0.5);
        Assert.AreEqual(130, w.TranslationY, 0.5);
        Assert.AreEqual(460, w.WidthRequest, 0.5);
        Assert.AreEqual(320, w.HeightRequest, 0.5);

        // BottomLeft corner
        w.TranslationX = 200;
        w.TranslationY = 150;
        w.WidthRequest = 400;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeBottomLeft", GestureStatus.Started);
        SendResizePan(w, "OnResizeBottomLeft", GestureStatus.Running, totalX: -30, totalY: 50);
        Assert.AreEqual(170, w.TranslationX, 0.5);
        Assert.AreEqual(150, w.TranslationY, 0.5);
        Assert.AreEqual(430, w.WidthRequest, 0.5);
        Assert.AreEqual(350, w.HeightRequest, 0.5);

        // BottomRight corner
        w.TranslationX = 200;
        w.TranslationY = 150;
        w.WidthRequest = 400;
        w.HeightRequest = 300;
        SendResizePan(w, "OnResizeBottomRight", GestureStatus.Started);
        SendResizePan(w, "OnResizeBottomRight", GestureStatus.Running, totalX: 70, totalY: 40);
        Assert.AreEqual(470, w.WidthRequest, 0.5);
        Assert.AreEqual(340, w.HeightRequest, 0.5);
    });

    [TestMethod]
    public void ResizeHandles_DisabledAndReleaseSnapState_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 700);
        var w = CreateWindow("SnapResize", 400, 300);
        view.AddWindow(w);

        Assert.IsTrue(view.SnapWindow(w, WindowSnapZone.LeftHalf));
        Assert.AreEqual(WindowSnapZone.LeftHalf, view.GetSnapZone(w));

        SendResizePan(w, "OnResizeRight", GestureStatus.Started);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w), "Resizing must release snap state.");
        Assert.IsFalse(w.PreSnapBounds.HasValue);

        w.IsResizable = false;
        var beforeW = w.WidthRequest;
        SendResizePan(w, "OnResizeRight", GestureStatus.Started);
        SendResizePan(w, "OnResizeRight", GestureStatus.Running, totalX: 150);
        Assert.AreEqual(beforeW, w.WidthRequest, 0.5, "Disabled resize must ignore pan updates.");
    });

    #endregion

    #region Pointer-Driven Snap Detection & Preview

    [TestMethod]
    public void DragSnapDetection_CornersEdgesTopCenterAndGuards_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 800);
        view.SnapThreshold = 12;
        view.IsContentChooserEnabled = false;
        view.IsAutoArrangeEnabled = false;
        var w = CreateWindow("SnapDrag", 400, 300);
        view.AddWindow(w);

        // Jitter below drag distance threshold must NOT snap
        SimulateDrag(view, w, pointerX: 2, pointerY: 400, dragDistance: 3);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w));

        // Pointer far outside container must NOT snap
        SimulateDrag(view, w, pointerX: -50, pointerY: 400, dragDistance: 100);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w));

        // Canceled drag must NOT snap
        SimulateDrag(view, w, pointerX: 2, pointerY: 400, dragDistance: 100, isCanceled: true);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w));

        // All corners & edges
        var cases = new (double Px, double Py, WindowSnapZone Expected)[]
        {
            (2, 2, WindowSnapZone.TopLeftQuarter),
            (998, 2, WindowSnapZone.TopRightQuarter),
            (2, 798, WindowSnapZone.BottomLeftQuarter),
            (998, 798, WindowSnapZone.BottomRightQuarter),
            (2, 400, WindowSnapZone.LeftHalf),
            (998, 400, WindowSnapZone.RightHalf),
            (500, 798, WindowSnapZone.BottomHalf),
            (100, 2, WindowSnapZone.Full),
        };

        foreach (var (px, py, expected) in cases)
        {
            SimulateDrag(view, w, px, py);
            Assert.AreEqual(expected, view.GetSnapZone(w), $"Expected {expected} at ({px}, {py}).");
        }

        // TopCenter with LayoutPicker disabled falls back to Full snap
        view.IsLayoutPickerEnabled = false;
        SimulateDrag(view, w, 500, 2);
        Assert.AreEqual(WindowSnapZone.Full, view.GetSnapZone(w));

        // Disabling snapping prevents snapping on drop
        view.IsWindowSnappingEnabled = false;
        SimulateDrag(view, w, 2, 400);
        Assert.AreEqual(WindowSnapZone.None, view.GetSnapZone(w), "Drag start cleared previous snap and disabled snapping must not re-snap.");
    });

    [TestMethod]
    public void DragSnapPreview_RespectsIsSnapPreviewEnabled()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 800);
        var w = CreateWindow("Preview", 400, 300);
        view.AddWindow(w);

        var overlay = view.FindByName<Border>("SnapPreviewOverlay");
        Assert.IsNotNull(overlay);

        view.IsSnapPreviewEnabled = true;
        InvokePrivate(view, "OnItemDragStarted", w, MakeBoundsArgs(w, 2, 400, 0));
        InvokePrivate(view, "OnItemDragging", w, MakeBoundsArgs(w, 2, 400, 50));
        Assert.IsTrue(overlay.IsVisible);
        Assert.AreEqual(500, overlay.WidthRequest, 0.5);

        view.IsSnapPreviewEnabled = false;
        InvokePrivate(view, "OnItemDragging", w, MakeBoundsArgs(w, 998, 400, 50));
        Assert.IsFalse(overlay.IsVisible, "Snap preview must stay hidden when IsSnapPreviewEnabled is false.");

        InvokePrivate(view, "OnItemDragCompleted", w, MakeBoundsArgs(w, 998, 400, 50));
        Assert.AreEqual(WindowSnapZone.RightHalf, view.GetSnapZone(w), "Snap still applies on drop when preview is disabled.");
    });

    #endregion

    #region Layout Picker & Content Chooser Flows

    [TestMethod]
    public void LayoutPickerAndContentChooser_FourQuadrantFlow_Works()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1200, 800);
        view.IsLayoutPickerEnabled = true;
        view.IsContentChooserEnabled = true;

        var w1 = CreateWindow("Primary");
        var w2 = CreateWindow("Second");
        var w3 = CreateWindow("Third");
        var w4 = CreateWindow("Fourth");
        view.AddWindow(w1);
        view.AddWindow(w2);
        view.AddWindow(w3);
        view.AddWindow(w4);

        // Drop w1 at TopCenter -> shows layout picker
        SimulateDrag(view, w1, pointerX: 600, pointerY: 2, dragDistance: 60);
        Assert.IsTrue(GetPrivateField<bool>(view, "_isLayoutPickerShowing"));

        var fourQuadOption = new SnapLayoutOption
        {
            Type = SnapLayoutType.FourQuadrant,
            DisplayName = "4 Quadrants",
            Zones =
            [
                WindowSnapZone.TopLeftQuarter,
                WindowSnapZone.TopRightQuarter,
                WindowSnapZone.BottomLeftQuarter,
                WindowSnapZone.BottomRightQuarter
            ],
            ColumnRatios = [0.5, 0.5],
            Rows = 2
        };

        InvokePrivate(view, "OnLayoutOptionSelected", fourQuadOption);
        Assert.AreEqual(WindowSnapZone.TopLeftQuarter, view.GetSnapZone(w1));
        Assert.IsTrue(GetPrivateField<bool>(view, "_isContentChooserShowing"));

        // Select remaining windows sequentially through ContentChooser
        InvokePrivate(view, "OnContentChooserItemSelected", w2);
        Assert.AreEqual(WindowSnapZone.TopRightQuarter, view.GetSnapZone(w2));
        Assert.IsTrue(GetPrivateField<bool>(view, "_isContentChooserShowing"));

        InvokePrivate(view, "OnContentChooserItemSelected", w3);
        Assert.AreEqual(WindowSnapZone.BottomLeftQuarter, view.GetSnapZone(w3));
        Assert.IsTrue(GetPrivateField<bool>(view, "_isContentChooserShowing"));

        InvokePrivate(view, "OnContentChooserItemSelected", w4);
        Assert.AreEqual(WindowSnapZone.BottomRightQuarter, view.GetSnapZone(w4));
        Assert.IsFalse(GetPrivateField<bool>(view, "_isContentChooserShowing"), "ContentChooser must dismiss after last zone is filled.");
    });

    [TestMethod]
    public void ContentChooser_DismissAndDragStartDismiss_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 800);
        view.IsContentChooserEnabled = true;

        var w1 = CreateWindow("W1");
        var w2 = CreateWindow("W2");
        view.AddWindow(w1);
        view.AddWindow(w2);

        SimulateDrag(view, w1, pointerX: 2, pointerY: 400);
        Assert.AreEqual(WindowSnapZone.LeftHalf, view.GetSnapZone(w1));
        Assert.IsTrue(GetPrivateField<bool>(view, "_isContentChooserShowing"));

        // Starting a new drag dismisses open ContentChooser
        InvokePrivate(view, "OnItemDragStarted", w2, MakeBoundsArgs(w2, 200, 200, 0));
        Assert.IsFalse(GetPrivateField<bool>(view, "_isContentChooserShowing"));
    });

    [TestMethod]
    public void AutoArrangeOnWindowMoved_RespectsOverlapThreshold()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1200, 800);
        view.IsWindowSnappingEnabled = false;
        view.IsAutoArrangeEnabled = true;
        view.AutoArrangeOnWindowMoved = true;
        view.AutoArrangeMode = WindowArrangeMode.Horizontal;

        var w1 = CreateWindow("A", 400, 300);
        var w2 = CreateWindow("B", 400, 300);
        w1.TranslationX = 100;
        w1.TranslationY = 100;
        w2.TranslationX = 480; // tiny overlap (20px * 300 = 6000 / 120000 = 5% < 20%)
        w2.TranslationY = 100;
        view.AddWindow(w1);
        view.AddWindow(w2);

        SimulateDrag(view, w2, 500, 120);
        Assert.AreEqual(480, w2.TranslationX, 0.5, "Small overlap (<20%) must not trigger auto-arrange.");

        // Heavy overlap (>=20%)
        w2.TranslationX = 150;
        w2.TranslationY = 100;
        SimulateDrag(view, w2, 200, 120);
        Assert.AreNotEqual(150, w2.TranslationX, "Significant overlap (>=20%) must trigger auto-arrange.");
        Assert.AreEqual(w1.WidthRequest, w2.WidthRequest, 0.5);
    });

    #endregion

    #region Taskbar & Container Lifecycle

    [TestMethod]
    public void Taskbar_TitleSyncTapRestoreAndHeightChange_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1200, 800);
        view.TaskbarVisibility = TaskbarVisibilityMode.Auto;
        view.TaskbarHeight = 40;

        var taskbar = view.FindByName<Border>("Taskbar");
        var taskbarItems = view.FindByName<HorizontalStackLayout>("TaskbarItemsContainer");
        Assert.IsNotNull(taskbar);
        Assert.IsNotNull(taskbarItems);
        Assert.IsFalse(taskbar.IsVisible);

        var w1 = CreateWindow("Alpha", 400, 300);
        var w2 = CreateWindow("Beta", 400, 300);
        view.AddWindow(w1);
        view.AddWindow(w2);
        Assert.IsTrue(view.SnapWindow(w2, WindowSnapZone.RightHalf));
        Assert.AreEqual(800, w2.HeightRequest, 0.5);

        w1.Minimize();
        Assert.IsTrue(taskbar.IsVisible);
        Assert.HasCount(1, taskbarItems.Children);
        Assert.AreEqual(760, w2.HeightRequest, 0.5, "Auto taskbar showing must shrink snapped window height.");

        // Title change updates taskbar button label
        w1.Title = "Alpha Renamed";
        var border = (Border)taskbarItems.Children[0];
        var label = (Label)border.Content!;
        Assert.AreEqual("Alpha Renamed", label.Text);

        // Changing taskbar height re-applies snaps
        view.TaskbarHeight = 60;
        Assert.AreEqual(740, w2.HeightRequest, 0.5);

        // Tapping taskbar item restores and activates window
        InvokePrivate(view, "OnTaskbarItemTapped", w1);
        Assert.IsFalse(w1.IsMinimized);
        Assert.IsTrue(w1.IsVisible);
        Assert.AreSame(w1, view.ActiveWindow);
        Assert.IsFalse(taskbar.IsVisible);
        Assert.AreEqual(800, w2.HeightRequest, 0.5);
    });

    [TestMethod]
    public void ContainerSizeChangedAndUnloaded_UpdateAndCleanUp()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = CreateSizedView(1000, 800);
        var snapped = CreateWindow("Snapped");
        var floating = CreateWindow("Floating", 300, 200);
        floating.TranslationX = 680;
        floating.TranslationY = 580;
        view.AddWindow(snapped);
        view.AddWindow(floating);

        Assert.IsTrue(view.SnapWindow(snapped, WindowSnapZone.LeftHalf));

        // Shrink container -> snapped updates and floating clamps back inside
        ResizeView(view, 800, 600);
        InvokePrivate(view, "OnContainerSizeChanged", view, EventArgs.Empty);
        Assert.AreEqual(400, snapped.WidthRequest, 0.5);
        Assert.AreEqual(600, snapped.HeightRequest, 0.5);
        Assert.IsLessThanOrEqualTo(800.5, floating.TranslationX + floating.WidthRequest);
        Assert.IsLessThanOrEqualTo(600.5, floating.TranslationY + floating.HeightRequest);

        // Unload cleans up internal tracking
        InvokePrivate(view, "OnUnloaded", view, EventArgs.Empty);
        var managed = GetPrivateField<HashSet<MultiWindowItem>>(view, "_managedWindows");
        var snaps = GetPrivateField<Dictionary<MultiWindowItem, WindowSnapZone>>(view, "_snapStates");
        Assert.IsEmpty(managed);
        Assert.IsEmpty(snaps);
    });

    #endregion

    #region In-Window Dialogs & Popups

    [TestMethod]
    public async Task InWindowDialogs_AlertPromptAndActionSheet_Work()
    {
        await MauiUnitTestEnvironment.RunOnUiThreadAsync(async () =>
        {
            var w = CreateWindow("DialogHost");
            InvokePrivate(w, "OnApplyTemplate");

            // Alert accept
            var alertAcceptTask = w.DisplayAlertAsync("Confirm", "Proceed?", "Yes", "No");
            var okBtn = GetTemplateChild<Button>(w, "DialogOkBtn");
            InvokePrivate(w, "OnDialogOkClicked", okBtn, EventArgs.Empty);
            Assert.IsTrue(await alertAcceptTask);

            // Alert cancel
            var alertCancelTask = w.DisplayAlertAsync("Confirm", "Proceed?", "Yes", "No");
            var cancelBtn = GetTemplateChild<Button>(w, "DialogCancelBtn");
            InvokePrivate(w, "OnDialogCancelClicked", cancelBtn, EventArgs.Empty);
            Assert.IsFalse(await alertCancelTask);

            // Prompt accept with input
            var promptTask = w.DisplayPromptAsync("Rename", "Enter name", "Save", "Cancel", initialValue: "Old");
            var input = GetTemplateChild<Entry>(w, "DialogInput");
            input.Text = "NewName";
            InvokePrivate(w, "OnDialogOkClicked", okBtn, EventArgs.Empty);
            Assert.AreEqual("NewName", await promptTask);

            // Prompt cancel returns null
            var promptCancelTask = w.DisplayPromptAsync("Rename", "Enter name");
            InvokePrivate(w, "OnDialogCancelClicked", cancelBtn, EventArgs.Empty);
            Assert.IsNull(await promptCancelTask);

            // ActionSheet selection
            var sheetTask = w.DisplayActionSheetAsync("Choose", "Cancel", "Delete", "Copy", "Move");
            InvokePrivate(w, "OnActionSheetButtonClicked", "Copy");
            Assert.AreEqual("Copy", await sheetTask);

            // ActionSheet cancel
            var sheetCancelTask = w.DisplayActionSheetAsync("Choose", "Dismiss", null, "Copy");
            var sheetCancelBtn = GetTemplateChild<Button>(w, "ActionSheetCancelBtn");
            InvokePrivate(w, "OnActionSheetCancelClicked", sheetCancelBtn, EventArgs.Empty);
            Assert.AreEqual("Dismiss", await sheetCancelTask);
        });
    }

    [TestMethod]
    public async Task InWindowPopups_OpenReplaceAndHideFiltering_Work()
    {
        await MauiUnitTestEnvironment.RunOnUiThreadAsync(async () =>
        {
            var w = CreateWindow("PopupHost");
            InvokePrivate(w, "OnApplyTemplate");

            var overlay = GetTemplateChild<Grid>(w, "PopupOverlay");
            var backdrop = GetTemplateChild<BoxView>(w, "PopupBackdrop");
            var container = GetTemplateChild<Border>(w, "PopupContainer");

            var p1 = new MultiWindowItemPopup
            {
                Content = new Label { Text = "Popup 1" },
                CanBeDismissedByTappingOutsideOfPopup = true
            };
            var p1Opened = 0;
            var p1Closed = 0;
            p1.Opened += (_, _) => p1Opened++;
            p1.Closed += (_, _) => p1Closed++;

            await w.ShowPopupAsync(p1);
            Assert.IsTrue(overlay.IsVisible);
            Assert.AreSame(p1.Content, container.Content);
            Assert.AreEqual(1, p1Opened);
            Assert.HasCount(1, backdrop.GestureRecognizers);

            // Showing another popup replaces p1 and closes it
            var p2 = new MultiWindowItemPopup
            {
                Content = new Label { Text = "Popup 2" },
                CanBeDismissedByTappingOutsideOfPopup = false
            };
            var p2Closed = 0;
            p2.Closed += (_, _) => p2Closed++;

            await w.ShowPopupAsync(p2);
            Assert.AreEqual(1, p1Closed, "Replacing popup must close previous popup.");
            Assert.AreSame(p2.Content, container.Content);
            Assert.IsEmpty(backdrop.GestureRecognizers, "Non-dismissible popup must not attach backdrop tap gesture.");

            // HidePopupAsync with a different popup must NOT close current popup
            await w.HidePopupAsync(p1, animate: false);
            Assert.IsTrue(overlay.IsVisible);
            Assert.AreEqual(0, p2Closed);

            // Hiding matching popup closes it and clears content
            await w.HidePopupAsync(p2, animate: false);
            Assert.IsFalse(overlay.IsVisible);
            Assert.IsNull(container.Content);
            Assert.AreEqual(1, p2Closed);
        });
    }

    #endregion
}
