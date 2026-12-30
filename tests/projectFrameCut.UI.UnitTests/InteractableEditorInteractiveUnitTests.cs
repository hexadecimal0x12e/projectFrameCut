using System.Reflection;
using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.Controls;
using projectFrameCut.DraftStuff;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Shared;
using EditorView = projectFrameCut.InteractableEditor.InteractableEditor;

namespace projectFrameCut.UI.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class InteractableEditorInteractiveUnitTests
{
    private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    private static object? InvokePrivate(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, NonPublicInstance)
            ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        return method.Invoke(target, args);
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

    private static (EditorView Editor, ClipElementUI Clip, object State) CreateEditorWithClip(
        double videoWidth = 1920,
        double videoHeight = 1080,
        double canvasWidth = 960,
        double canvasHeight = 540,
        int targetX = 200,
        int targetY = 100,
        int targetWidth = 400,
        int targetHeight = 300,
        bool allowFreeScale = true)
    {
        var editor = new EditorView();
        editor.Init(() => Task.CompletedTask, videoWidth, videoHeight);
        SetPrivateField(editor, "_canvasWidth", canvasWidth);
        SetPrivateField(editor, "_canvasHeight", canvasHeight);

        var clip = ClipElementUI.CreateClip(0, 120, 0, labelText: "TestClip");
        clip.TargetX = targetX;
        clip.TargetY = targetY;
        clip.TargetWidth = targetWidth;
        clip.TargetHeight = targetHeight;
        clip.IsMoveable = true;
        clip.IsHorizontalResizable = true;
        clip.IsVerticalResizable = true;
        clip.AllowFreeScaleResize = allowFreeScale;
        clip.ShouldDisplayInUI = true;
        clip.Rotation = 0;

        editor.Clips[clip.Id] = clip;
        var allClips = new Dictionary<Guid, ClipElementUI> { [clip.Id] = clip };
        SetPrivateField(editor, "_allClips", allClips);

        editor.SetClip(clip, null);
        editor.SelectClip(clip.Id);

        var state = GetPrivateField<object>(editor, "_activeState")
            ?? throw new InvalidOperationException("Expected active clip overlay state after SelectClip.");

        return (editor, clip, state);
    }

    private static T GetStateProperty<T>(object state, string propName)
    {
        var prop = state.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMemberException(state.GetType().FullName, propName);
        return (T)prop.GetValue(state)!;
    }

    private static void SendClipPan(EditorView editor, object state, GestureStatus status, double totalX = 0, double totalY = 0)
        => InvokePrivate(editor, "OnClipPanUpdated", state, new PanUpdatedEventArgs(status, 1, totalX, totalY));

    private static void SendResizePan(EditorView editor, object state, EditorView.ResizeHandle handle, GestureStatus status, double totalX = 0, double totalY = 0)
        => InvokePrivate(editor, "OnResizePanUpdated", state, handle, new PanUpdatedEventArgs(status, 1, totalX, totalY));

    #region InteractableEditor Clip Pan

    [TestMethod]
    public void InteractableEditor_ClipPan_TranslatesCommitsAndPreservesSize()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        // canvas 960x540, video 1920x1080 => scale = 0.5
        var (editor, clip, state) = CreateEditorWithClip(targetX: 200, targetY: 100, targetWidth: 400, targetHeight: 300);
        editor.EnableSnapping = false;
        editor.EnableKeyframeRecording = true;

        var keyframes = new List<(uint Frame, ClipPositionTuple Pos, EditorView.ResizeHandle Handle)>();
        SetPrivateField(editor, "_keyframeCandidateCapturedCallback",
            (Action<string, uint, ClipPositionTuple, EditorView.ResizeHandle>)((_, f, p, h) => keyframes.Add((f, p, h))));

        var root = GetStateProperty<AbsoluteLayout>(state, "Root");

        SendClipPan(editor, state, GestureStatus.Started);
        Assert.IsTrue(editor.IsInteractiveManipulationInProgress);

        // Redundant Started during active pan must not reset origin
        SendClipPan(editor, state, GestureStatus.Running, totalX: 50, totalY: 25); // +100, +50 in video space
        SendClipPan(editor, state, GestureStatus.Started);
        Assert.IsTrue(editor.IsInteractiveManipulationInProgress);

        SendClipPan(editor, state, GestureStatus.Completed, totalX: 50, totalY: 25);
        Assert.IsFalse(editor.IsInteractiveManipulationInProgress);
        Assert.AreEqual(0, root.TranslationX, 0.001, "TranslationX must reset to 0 after commit.");
        Assert.AreEqual(0, root.TranslationY, 0.001, "TranslationY must reset to 0 after commit.");
        Assert.AreEqual(300, clip.TargetX);
        Assert.AreEqual(150, clip.TargetY);
        Assert.AreEqual(400, clip.TargetWidth, "Pan gesture must never drift TargetWidth.");
        Assert.AreEqual(300, clip.TargetHeight, "Pan gesture must never drift TargetHeight.");
        Assert.HasCount(1, keyframes);
        Assert.AreEqual(EditorView.ResizeHandle.ClipPan, keyframes[0].Handle);
    });

    [TestMethod]
    public void InteractableEditor_ClipPan_LockLayoutNonMoveableAndCancel_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var (editor, clip, state) = CreateEditorWithClip(targetX: 200, targetY: 100, targetWidth: 400, targetHeight: 300);
        editor.EnableSnapping = false;
        var root = GetStateProperty<AbsoluteLayout>(state, "Root");

        // LockLayout blocks pan
        editor.LockLayout = true;
        SendClipPan(editor, state, GestureStatus.Started);
        SendClipPan(editor, state, GestureStatus.Running, totalX: 100, totalY: 100);
        SendClipPan(editor, state, GestureStatus.Completed, totalX: 100, totalY: 100);
        Assert.AreEqual(200, clip.TargetX);
        Assert.AreEqual(100, clip.TargetY);
        editor.LockLayout = false;

        // Non-moveable clip blocks pan
        clip.IsMoveable = false;
        SendClipPan(editor, state, GestureStatus.Started);
        SendClipPan(editor, state, GestureStatus.Running, totalX: 100, totalY: 100);
        SendClipPan(editor, state, GestureStatus.Completed, totalX: 100, totalY: 100);
        Assert.AreEqual(200, clip.TargetX);
        clip.IsMoveable = true;

        // Cancel resets translation and does not commit
        SendClipPan(editor, state, GestureStatus.Started);
        SendClipPan(editor, state, GestureStatus.Running, totalX: 80, totalY: 60);
        SendClipPan(editor, state, GestureStatus.Canceled, totalX: 80, totalY: 60);
        Assert.IsFalse(editor.IsInteractiveManipulationInProgress);
        Assert.AreEqual(0, root.TranslationX, 0.001);
        Assert.AreEqual(0, root.TranslationY, 0.001);
        Assert.AreEqual(200, clip.TargetX);
        Assert.AreEqual(100, clip.TargetY);
    });

    #endregion

    #region InteractableEditor Corner Resize

    [TestMethod]
    public void InteractableEditor_Resize_FreeScaleAllCornersAndTransformReset_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        // scale = 0.5
        var (editor, clip, state) = CreateEditorWithClip(targetX: 400, targetY: 200, targetWidth: 400, targetHeight: 300, allowFreeScale: true);
        editor.EnableSnapping = false;
        editor.EnableKeyframeRecording = true;
        var root = GetStateProperty<AbsoluteLayout>(state, "Root");
        var sizeLabel = GetStateProperty<Label>(state, "SizeLabel");

        var keyframes = new List<EditorView.ResizeHandle>();
        SetPrivateField(editor, "_keyframeCandidateCapturedCallback",
            (Action<string, uint, ClipPositionTuple, EditorView.ResizeHandle>)((_, _, _, h) => keyframes.Add(h)));

        // BottomRight (+50, +40 display => +100, +80 video)
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Started);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Running, totalX: 50, totalY: 40);
        Assert.IsTrue(sizeLabel.IsVisible);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Completed, totalX: 50, totalY: 40);
        Assert.AreEqual(400, clip.TargetX);
        Assert.AreEqual(200, clip.TargetY);
        Assert.AreEqual(500, clip.TargetWidth);
        Assert.AreEqual(380, clip.TargetHeight);
        Assert.AreEqual(1, root.ScaleX, 0.001, "ScaleX must reset to 1 after resize completes.");
        Assert.AreEqual(1, root.ScaleY, 0.001, "ScaleY must reset to 1 after resize completes.");
        Assert.AreEqual(0, root.TranslationX, 0.001);
        Assert.AreEqual(0, root.TranslationY, 0.001);
        Assert.IsFalse(sizeLabel.IsVisible);

        // TopLeft (-20, -15 display => -40, -30 video)
        SendResizePan(editor, state, EditorView.ResizeHandle.TopLeft, GestureStatus.Started);
        SendResizePan(editor, state, EditorView.ResizeHandle.TopLeft, GestureStatus.Running, totalX: -20, totalY: -15);
        SendResizePan(editor, state, EditorView.ResizeHandle.TopLeft, GestureStatus.Completed, totalX: -20, totalY: -15);
        Assert.AreEqual(360, clip.TargetX);
        Assert.AreEqual(170, clip.TargetY);
        Assert.AreEqual(540, clip.TargetWidth);
        Assert.AreEqual(410, clip.TargetHeight);

        Assert.HasCount(2, keyframes);
        Assert.AreEqual(EditorView.ResizeHandle.BottomRight, keyframes[0]);
        Assert.AreEqual(EditorView.ResizeHandle.TopLeft, keyframes[1]);
    });

    [TestMethod]
    public void InteractableEditor_Resize_AspectLockedAxisConstraintsAndCancel_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var (editor, clip, state) = CreateEditorWithClip(targetX: 200, targetY: 200, targetWidth: 400, targetHeight: 200, allowFreeScale: false);
        editor.EnableSnapping = false;

        // Aspect locked resize: width grows from 400 to 600 (+100 display), height must become 300
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Started);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Running, totalX: 100, totalY: 20);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Completed, totalX: 100, totalY: 20);
        Assert.AreEqual(600, clip.TargetWidth);
        Assert.AreEqual(300, clip.TargetHeight);

        // Disable vertical resize on free-scale clip
        clip.AllowFreeScaleResize = true;
        clip.IsVerticalResizable = false;
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Started);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Running, totalX: 50, totalY: 100);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Completed, totalX: 50, totalY: 100);
        Assert.AreEqual(700, clip.TargetWidth);
        Assert.AreEqual(300, clip.TargetHeight, "Vertical resize disabled must keep height unchanged.");

        // Cancel leaves clip unchanged
        var root = GetStateProperty<AbsoluteLayout>(state, "Root");
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Started);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Running, totalX: 80, totalY: 0);
        SendResizePan(editor, state, EditorView.ResizeHandle.BottomRight, GestureStatus.Canceled, totalX: 80, totalY: 0);
        Assert.AreEqual(700, clip.TargetWidth);
        Assert.AreEqual(1, root.ScaleX, 0.001);
        Assert.IsFalse(editor.IsInteractiveManipulationInProgress);
    });

    #endregion

    #region InteractableEditor Snapping

    [TestMethod]
    public void InteractableEditor_Snapping_EdgesCentersRefLinesAndOtherClips_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var (editor, clip, _) = CreateEditorWithClip(videoWidth: 1920, videoHeight: 1080, targetX: 100, targetY: 100, targetWidth: 400, targetHeight: 300);
        editor.EnableSnapping = true;
        editor.AllowClipOutOfBounds = false;

        // Add reference line at x=600
        editor.AddReferenceLine("v600", 600, EditorView.ReferenceLineOrientation.Vertical);

        // Add another visible clip at x=1200..1500
        var other = ClipElementUI.CreateClip(0, 120, 1, labelText: "Other");
        other.TargetX = 1200;
        other.TargetY = 200;
        other.TargetWidth = 300;
        other.TargetHeight = 200;
        other.ShouldDisplayInUI = true;
        SetPrivateField(editor, "_allClips", new Dictionary<Guid, ClipElementUI> { [clip.Id] = clip, [other.Id] = other });

        // Snap left edge to canvas left (0)
        var snappedLeft = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(8, 100, 400, 300), 20.0, null)!;
        Assert.AreEqual(0, snappedLeft.X, 0.001);

        // Snap center X to canvas center (960)
        var snappedCenter = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(752, 100, 400, 300), 20.0, null)!;
        Assert.AreEqual(760, snappedCenter.X, 0.001);

        // Snap left edge to vertical reference line (600)
        var snappedRef = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(610, 100, 400, 300), 20.0, null)!;
        Assert.AreEqual(600, snappedRef.X, 0.001);

        // Snap right edge to other clip left edge (1200)
        var snappedOther = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(792, 100, 400, 300), 20.0, null)!;
        Assert.AreEqual(800, snappedOther.X, 0.001);

        // Threshold 0 disables snapping
        var unsnapped = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(8, 100, 400, 300), 0.0, null)!;
        Assert.AreEqual(8, unsnapped.X, 0.001);

        // Resize BottomRight snaps right edge to reference line (600) by adjusting width
        var snappedResize = (Rect)InvokePrivate(editor, "ApplyClipSnapping", new Rect(100, 100, 492, 300), 20.0, EditorView.ResizeHandle.BottomRight)!;
        Assert.AreEqual(500, snappedResize.Width, 0.001);

        // Aspect-locked snap keeps opposite corner (TopLeft at 100, 100) fixed
        SetPrivateField(editor, "_startW", 400.0);
        SetPrivateField(editor, "_startH", 300.0);
        var aspectSnapped = (Rect)InvokePrivate(editor, "ApplyAspectLockedClipSnapping", new Rect(100, 100, 492, 369), 20.0, EditorView.ResizeHandle.BottomRight)!;
        Assert.AreEqual(100, aspectSnapped.X, 0.001);
        Assert.AreEqual(100, aspectSnapped.Y, 0.001);
        Assert.AreEqual(500, aspectSnapped.Width, 0.001);
        Assert.AreEqual(375, aspectSnapped.Height, 0.5);
    });

    #endregion

    #region Viewport Zoom & Reference Line Presets

    [TestMethod]
    public void InteractableEditor_ZoomClampPanAndButtons_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var editor = new EditorView();
        editor.Init(() => Task.CompletedTask, 1920, 1080);
        SetPrivateField(editor, "_canvasWidth", 800.0);
        SetPrivateField(editor, "_canvasHeight", 450.0);

        var zoomOut = editor.FindByName<Button>("ZoomOutButton");
        var zoomIn = editor.FindByName<Button>("ZoomInButton");
        var zoomContent = editor.FindByName<Grid>("ZoomContent");
        Assert.IsNotNull(zoomOut);
        Assert.IsNotNull(zoomIn);
        Assert.IsNotNull(zoomContent);

        Assert.IsFalse(zoomOut.IsEnabled, "ZoomOut must be disabled at min zoom (1x).");
        Assert.IsTrue(zoomIn.IsEnabled);

        InvokePrivate(editor, "ApplyZoom", 2.0, 400.0, 225.0);
        Assert.AreEqual(2.0, zoomContent.Scale, 0.001);
        Assert.IsTrue(zoomOut.IsEnabled);
        Assert.IsTrue(zoomIn.IsEnabled);

        // Pan beyond bounds clamps to [canvas*(1-scale), 0] => [-800, 0], [-450, 0]
        InvokePrivate(editor, "PanViewportBy", 5000.0, 5000.0);
        Assert.AreEqual(0, zoomContent.TranslationX, 0.001);
        Assert.AreEqual(0, zoomContent.TranslationY, 0.001);
        InvokePrivate(editor, "PanViewportBy", -5000.0, -5000.0);
        Assert.AreEqual(-800, zoomContent.TranslationX, 0.001);
        Assert.AreEqual(-450, zoomContent.TranslationY, 0.001);

        // Center round-trip
        InvokePrivate(editor, "SetViewportCenter", 0.5, 0.5);
        var center = (Point)InvokePrivate(editor, "GetViewportCenterNormalized")!;
        Assert.AreEqual(0.5, center.X, 0.01);
        Assert.AreEqual(0.5, center.Y, 0.01);

        // Clamp upper boundary to 8x
        InvokePrivate(editor, "ApplyZoom", 99.0, 400.0, 225.0);
        Assert.AreEqual(8.0, zoomContent.Scale, 0.001);
        Assert.IsFalse(zoomIn.IsEnabled, "ZoomIn must be disabled at max zoom (8x).");

        // Zoom out button steps down
        InvokePrivate(editor, "ZoomOutButton_Clicked", zoomOut, EventArgs.Empty);
        Assert.AreEqual(8.0 / 1.25, zoomContent.Scale, 0.01);
    });

    [TestMethod]
    public void InteractableEditor_ReferenceLinePresetsAndInvalidJson_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var editor = new EditorView();
        editor.Init(() => Task.CompletedTask, 1920, 1080);

        editor.AddThirdsGuides();
        Assert.HasCount(4, editor.ReferenceLines);
        Assert.AreEqual(360, editor.ReferenceLines["third-h-1"].Position, 0.01);
        Assert.AreEqual(1280, editor.ReferenceLines["third-v-2"].Position, 0.01);

        editor.AddCenterGuides();
        Assert.HasCount(6, editor.ReferenceLines);
        Assert.AreEqual(540, editor.ReferenceLines["center-h"].Position, 0.01);
        Assert.AreEqual(960, editor.ReferenceLines["center-v"].Position, 0.01);

        editor.AddGoldenRatioGuides();
        Assert.HasCount(10, editor.ReferenceLines);

        // Invalid / empty JSON must preserve existing lines safely
        editor.RestoreReferenceLinesFromJson("not valid json");
        editor.RestoreReferenceLinesFromJson("");
        Assert.HasCount(10, editor.ReferenceLines);
    });

    #endregion

    #region LightweightInteractableEditor

    [TestMethod]
    public void LightweightInteractableEditor_ClippingAndStalePreviewCleanup_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var editor = new LightweightInteractableEditor();
        editor.SetCanvasSize(800, 450);
        editor.SetVideoSize(1920, 1080);

        var canvas = editor.FindByName<PreviewClipLayout>("PreviewCanvas");
        Assert.IsNotNull(canvas);
        Assert.IsNotNull(canvas.ClipBounds, "Default AllowClipOutOfBounds=false must set ClipBounds.");

        editor.AllowClipOutOfBounds = true;
        Assert.IsNull(canvas.ClipBounds, "AllowClipOutOfBounds=true must clear ClipBounds.");

        var c1 = ClipElementUI.CreateClip(0, 100, 0, labelText: "C1");
        c1.TargetX = 0; c1.TargetY = 0; c1.TargetWidth = 960; c1.TargetHeight = 540;
        var c2 = ClipElementUI.CreateClip(0, 100, 1, labelText: "C2");
        editor.SetInteractiveElements([new ClipElementUIInteractableAdapter(c1), new ClipElementUIInteractableAdapter(c2)]);

        // First batch adds both c1 and c2
        var applied1 = editor.ApplyPreparedPreviews(
            [
                new PreparedPreview(c1.Id, () => new BoxView { BackgroundColor = Colors.Red }, null, null, false),
                new PreparedPreview(c2.Id, () => new BoxView { BackgroundColor = Colors.Blue }, null, null, false)
            ], frame: 1);
        Assert.IsTrue(applied1);
        Assert.HasCount(2, canvas.Children.OfType<ContentView>().Where(v => v.IsVisible));

        // Second batch only contains c1 -> c2 must be hidden
        var applied2 = editor.ApplyPreparedPreviews(
            [
                new PreparedPreview(c1.Id, () => new BoxView { BackgroundColor = Colors.Green }, null, null, false)
            ], frame: 2);
        Assert.IsTrue(applied2);
        Assert.HasCount(1, canvas.Children.OfType<ContentView>().Where(v => v.IsVisible));
    });

    [TestMethod]
    public void NativeLightweightInteractableEditor_ClippingAndStalePreviewCleanup_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var editor = new NativeLightweightInteractableEditor();
        editor.SetCanvasSize(800, 450);
        editor.SetVideoSize(1920, 1080);

        Assert.IsInstanceOfType<LightweightInteractableView>(editor);
        Assert.IsNotNull(editor.ClipBounds, "Default AllowClipOutOfBounds=false must set ClipBounds on native editor.");

        editor.AllowClipOutOfBounds = true;
        Assert.IsNull(editor.ClipBounds, "AllowClipOutOfBounds=true must clear ClipBounds on native editor.");

        editor.UseCheckerboardBackground = true;
        Assert.IsTrue(editor.UseCheckerboardBackground);

        var c1 = ClipElementUI.CreateClip(0, 100, 0, labelText: "C1");
        c1.TargetX = 0; c1.TargetY = 0; c1.TargetWidth = 960; c1.TargetHeight = 540;
        var c2 = ClipElementUI.CreateClip(0, 100, 1, labelText: "C2");
        editor.SetInteractiveElements([new ClipElementUIInteractableAdapter(c1), new ClipElementUIInteractableAdapter(c2)]);

        var applied1 = editor.ApplyPreparedPreviews(
            [
                new PreparedPreview(c1.Id, () => new BoxView { BackgroundColor = Colors.Red }, null, null, false),
                new PreparedPreview(c2.Id, () => new BoxView { BackgroundColor = Colors.Blue }, null, null, false)
            ], frame: 1);
        Assert.IsTrue(applied1);
        Assert.HasCount(2, editor.Items.Values.Where(i => i.IsVisible && i.HasContent));

        // Second batch only contains c1 -> c2 must be hidden
        var applied2 = editor.ApplyPreparedPreviews(
            [
                new PreparedPreview(c1.Id, () => new BoxView { BackgroundColor = Colors.Green }, null, null, false)
            ], frame: 2);
        Assert.IsTrue(applied2);
        Assert.HasCount(1, editor.Items.Values.Where(i => i.IsVisible && i.HasContent));

        // Factory returns the concrete type selected by the switch
        Assert.IsInstanceOfType<LightweightInteractableEditor>(LightweightInteractableEditorFactory.Create(useNativeView: false));
        Assert.IsInstanceOfType<NativeLightweightInteractableEditor>(LightweightInteractableEditorFactory.Create(useNativeView: true));
    });

    #endregion

    #region ClipCropConfiguratorView & ClipPlaceConfiguratorView Gestures

    [TestMethod]
    public void ClipCropConfiguratorView_MoveResizeAndRotateGestures_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = new ClipCropConfiguratorView
        {
            RelativeWidth = 1000,
            RelativeHeight = 500,
            StartX = 100,
            StartY = 50,
            CropWidth = 400,
            CropHeight = 200,
            Enabled = true
        };

        var canvas = view.FindByName<AbsoluteLayout>("CropCanvas");
        Assert.IsNotNull(canvas);
        canvas.Frame = new Rect(0, 0, 500, 250); // scale = 0.5

        // Move pan (+50, +25 display => +100, +50 workspace)
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Running, 1, 50, 25));
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Completed, 1, 50, 25));
        Assert.AreEqual(200, view.StartX);
        Assert.AreEqual(100, view.StartY);
        Assert.AreEqual(400, view.CropWidth);
        Assert.AreEqual(200, view.CropHeight);

        // DisableMove blocks move pan
        view.DisableMove = true;
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Running, 1, 50, 25));
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Completed, 1, 50, 25));
        Assert.AreEqual(200, view.StartX);
        view.DisableMove = false;

        // Resize BottomRight (+50, +25 display => +100, +50 workspace)
        var brHandle = Enum.Parse(typeof(ClipCropConfiguratorView).GetNestedType("ResizeHandle", BindingFlags.NonPublic)!, "BottomRight");
        InvokePrivate(view, "OnResizePanUpdated", brHandle, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnResizePanUpdated", brHandle, new PanUpdatedEventArgs(GestureStatus.Running, 1, 50, 25));
        InvokePrivate(view, "OnResizePanUpdated", brHandle, new PanUpdatedEventArgs(GestureStatus.Completed, 1, 50, 25));
        Assert.AreEqual(500, view.CropWidth);
        Assert.AreEqual(250, view.CropHeight);

        // Rotate pan to the right of center updates Angle near +90 deg
        InvokePrivate(view, "OnRotatePanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnRotatePanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Running, 1, 88, 88));
        InvokePrivate(view, "OnRotatePanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Completed, 1, 88, 88));
        Assert.IsTrue(view.Angle > 60f && view.Angle <= 120f, $"Expected rotation near 90deg, got {view.Angle}.");

        // Non-Crop effect fallback resets state
        view.LoadFromProvider(null, null);
        Assert.AreEqual(0, view.StartX);
        Assert.AreEqual(1, view.CropWidth);
    });

    [TestMethod]
    public void ClipPlaceConfiguratorView_MoveAndAspectResizeGestures_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var view = new ClipPlaceConfiguratorView
        {
            RelativeWidth = 1000,
            RelativeHeight = 500,
            TargetX = 100,
            TargetY = 50,
            TargetWidth = 400,
            TargetHeight = 200,
            Enabled = true
        };

        var canvas = view.FindByName<AbsoluteLayout>("PlaceCanvas");
        Assert.IsNotNull(canvas);
        canvas.Frame = new Rect(0, 0, 500, 250); // scale = 0.5

        // Move pan (+50, +25 display => +100, +50 workspace)
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnSelectionPanUpdated", view, new PanUpdatedEventArgs(GestureStatus.Running, 1, 50, 25));
        Assert.AreEqual(200, view.TargetX);
        Assert.AreEqual(100, view.TargetY);

        // Resize BottomRight with MaintainAspectRatio = true (ratio 2:1)
        view.MaintainAspectRatio = true;
        var brHandle = Enum.Parse(typeof(ClipPlaceConfiguratorView).GetNestedType("ResizeHandle", BindingFlags.NonPublic)!, "BottomRight");
        InvokePrivate(view, "OnResizePanUpdated", brHandle, new PanUpdatedEventArgs(GestureStatus.Started, 1, 0, 0));
        InvokePrivate(view, "OnResizePanUpdated", brHandle, new PanUpdatedEventArgs(GestureStatus.Running, 1, 50, 5)); // +100 W => +50 H
        Assert.AreEqual(500, view.TargetWidth);
        Assert.AreEqual(250, view.TargetHeight);
    });

    #endregion
}
