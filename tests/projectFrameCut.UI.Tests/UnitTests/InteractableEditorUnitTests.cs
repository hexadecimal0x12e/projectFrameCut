using System.Text.Json;
using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.DraftStuff;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using EditorView = projectFrameCut.InteractableEditor.InteractableEditor;

namespace projectFrameCut.UI.Tests.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class InteractableEditorUnitTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    [TestMethod]
    public void InteractableEditor_PropertiesAndReferenceLinesRoundTrip_Work()
        => MauiUnitTestEnvironment.RunOnUiThread(() =>
    {
        var editor = new EditorView();
        int refLineChangedCount = 0;
        editor.ConfigureReferenceLinesChanged(() =>
        {
            refLineChangedCount++;
            return Task.CompletedTask;
        });

        editor.Init(() => Task.CompletedTask, 1920, 1080);

        editor.EnableSnapping = false;
        Assert.IsFalse(editor.EnableSnapping);
        editor.LockLayout = true;
        Assert.IsTrue(editor.LockLayout);

        editor.AllowClipOutOfBounds = true;
        Assert.IsFalse(editor.DisallowClipOutOfBounds);
        editor.DisallowClipOutOfBounds = true;
        Assert.IsFalse(editor.AllowClipOutOfBounds);

        editor.ShowReferenceLines = false;
        Assert.IsFalse(editor.ShowReferenceLines);
        editor.ShowAllBorders = true;
        Assert.IsTrue(editor.ShowAllBorders);
        editor.UseCheckerboardBackground = true;
        Assert.IsTrue(editor.UseCheckerboardBackground);

        // Thickness is clamped to [0.5, 10.0]
        editor.DefaultReferenceLineThickness = 0.1;
        Assert.AreEqual(0.5, editor.DefaultReferenceLineThickness, 0.001);
        editor.DefaultReferenceLineThickness = 25.0;
        Assert.AreEqual(10.0, editor.DefaultReferenceLineThickness, 0.001);
        editor.DefaultReferenceLineThickness = 2.5;
        Assert.AreEqual(2.5, editor.DefaultReferenceLineThickness, 0.001);

        editor.DefaultReferenceLineColor = Colors.Magenta;
        Assert.AreEqual(Colors.Magenta, editor.DefaultReferenceLineColor);

        editor.AddReferenceLine("h1", 0.5, EditorView.ReferenceLineOrientation.Horizontal, Colors.Cyan, 2.0);
        editor.AddReferenceLine("v1", 0.33, EditorView.ReferenceLineOrientation.Vertical, Colors.Yellow, 1.5);
        Assert.HasCount(2, editor.ReferenceLines);
        Assert.AreEqual(2, refLineChangedCount);

        editor.UpdateReferenceLineColor("h1", Colors.Red);
        editor.UpdateReferenceLineThickness("h1", 50.0);
        Assert.AreEqual(Colors.Red, editor.ReferenceLines["h1"].Color);
        Assert.AreEqual(10.0, editor.ReferenceLines["h1"].Thickness, 0.001);

        var json = editor.GetReferenceLinesJson();
        Assert.IsFalse(string.IsNullOrWhiteSpace(json));
        using var doc = JsonDocument.Parse(json);
        Assert.AreEqual(2, doc.RootElement.GetArrayLength());

        editor.ClearReferenceLines();
        Assert.IsEmpty(editor.ReferenceLines);

        int countBeforeRestore = refLineChangedCount;
        editor.RestoreReferenceLinesFromJson(json);
        Assert.HasCount(2, editor.ReferenceLines);
        Assert.AreEqual(countBeforeRestore, refLineChangedCount, "RestoreReferenceLinesFromJson must suppress change notifications.");
        Assert.AreEqual(0.5, editor.ReferenceLines["h1"].Position, 0.001);
        Assert.AreEqual(10.0, editor.ReferenceLines["h1"].Thickness, 0.001);

        editor.RemoveReferenceLine("v1");
        Assert.HasCount(1, editor.ReferenceLines);
        Assert.IsFalse(editor.ReferenceLines.ContainsKey("v1"));
    });

    [TestMethod]
    public void InteractableEditor_VolumeRenderOutputsPlaceholderAndPreviewHosts_Work()
    {
        var editor = new EditorView();
        editor.Init(() => Task.CompletedTask, 1280, 720);

        editor.ConfigurePreviewVolume(1.5f, _ => Task.CompletedTask);
        Assert.AreEqual(1.0f, editor.PreviewVolume, 0.001f);
        editor.ConfigurePreviewVolume(-0.5f, _ => Task.CompletedTask);
        Assert.AreEqual(0.0f, editor.PreviewVolume, 0.001f);
        editor.ConfigurePreviewVolume(0.4f, _ => Task.CompletedTask);
        Assert.AreEqual(0.4f, editor.PreviewVolume, 0.001f);

        editor.ConfigureRenderOutputs([(null, "Main"), (Guid.NewGuid(), "Sub 1")], () => Task.CompletedTask);
        editor.SetOutputPlaceholder(true);
        editor.SetOutputPlaceholder(false);

        editor.ConfigureInfoIndicator(true, "Test info");
        editor.ConfigureInfoIndicator(false, null);

        var liveContent = new BoxView { BackgroundColor = Colors.Green };
        editor.SetRealtimePreviewContent(liveContent);
        Assert.AreSame(liveContent, editor.LivePreviewerHost.Content);
        editor.SetRealtimePreviewContent(null);
        Assert.IsNull(editor.LivePreviewerHost.Content);

        editor.SetStaticPreviewVisible(false);
        editor.SetStaticPreviewVisible(true);
    }

    [TestMethod]
    public void LightweightInteractableEditor_SelectionAndPreparedPreviews_Work()
    {
        var editor = new LightweightInteractableEditor();
        editor.SetCanvasSize(800, 450);
        editor.SetVideoSize(1920, 1080);
        editor.SetCurrentFrame(10);
        editor.UseCheckerboardBackground = true;
        Assert.IsTrue(editor.UseCheckerboardBackground);

        var clip1 = ClipElementUI.CreateClip(0, 100, 0, labelText: "C1");
        clip1.TargetX = 100;
        clip1.TargetY = 50;
        clip1.TargetWidth = 400;
        clip1.TargetHeight = 200;
        var adapter1 = new ClipElementUIInteractableAdapter(clip1);

        var clip2 = ClipElementUI.CreateClip(100, 100, 1, labelText: "C2");
        var adapter2 = new ClipElementUIInteractableAdapter(clip2);

        editor.SetInteractiveElements([adapter1, adapter2]);
        editor.SetSelectedElement(clip1.Id);
        Assert.IsTrue(adapter1.IsSelected);
        Assert.IsFalse(adapter2.IsSelected);

        editor.SetSelectedElement(null);
        Assert.IsFalse(adapter1.IsSelected);

        var canvasView = new BoxView { BackgroundColor = Colors.Blue };
        var appliedCanvas = editor.ApplyPreparedPreviews(
            [new PreparedPreview(Guid.Empty, () => canvasView, null, null, isCanvasPreview: true)],
            frame: 12);
        Assert.IsTrue(appliedCanvas);

        var errorApplied = editor.ApplyPreparedPreviews(
            [new PreparedPreview(clip1.Id, null, "Decode failed", null, isCanvasPreview: false)],
            frame: 13);
        Assert.IsTrue(errorApplied);
    }

    [TestMethod]
    public void ClipCropConfiguratorView_NormalizationRoundTripAndEvents_Work()
    {
        var view = new ClipCropConfiguratorView();
        var events = new List<IEffectProvider>();
        view.ConfigurationChanged += (_, provider) => events.Add(provider);

        view.RelativeWidth = 1920;
        view.RelativeHeight = 1080;
        view.StartX = -20;
        view.StartY = -10;
        view.CropWidth = 0;
        view.CropHeight = -5;
        view.Angle = 45f;
        view.Enabled = true;

        Assert.AreEqual(0, view.StartX);
        Assert.AreEqual(0, view.StartY);
        Assert.AreEqual(1, view.CropWidth);
        Assert.AreEqual(1, view.CropHeight);
        Assert.AreEqual(45f, view.Angle, 0.01f);
        Assert.IsTrue(events.Count > 0);

        view.StartX = 100;
        view.StartY = 50;
        view.CropWidth = 640;
        view.CropHeight = 360;
        view.Angle = 15f;

        var providerId = Guid.NewGuid();
        var provider = view.BuildEffectProvider(providerId);
        Assert.AreEqual(providerId, provider.Id);
        Assert.AreEqual("Crop", provider.TypeName);
        Assert.IsTrue(provider.Enabled);

        var other = new ClipCropConfiguratorView();
        other.LoadFromProvider(provider);
        Assert.AreEqual(100, other.StartX);
        Assert.AreEqual(50, other.StartY);
        Assert.AreEqual(640, other.CropWidth);
        Assert.AreEqual(360, other.CropHeight);
        Assert.AreEqual(15f, other.Angle, 0.01f);

        other.LoadFromProvider(null, null);
        Assert.AreEqual(0, other.StartX);
        Assert.AreEqual(1, other.CropWidth);
    }

    [TestMethod]
    public void ClipPlaceConfiguratorView_LoadClampAndBuild_Work()
    {
        var view = new ClipPlaceConfiguratorView();
        ClipPositionTuple? lastEvent = null;
        view.ConfigurationChanged += pos => lastEvent = pos;

        view.RelativeWidth = 1280;
        view.RelativeHeight = 720;
        view.LoadFromPosition(new ClipPositionTuple(100, 80, 640, 360, false, 12.5f, 0.75f));

        Assert.AreEqual(100, view.TargetX);
        Assert.AreEqual(80, view.TargetY);
        Assert.AreEqual(640, view.TargetWidth);
        Assert.AreEqual(360, view.TargetHeight);
        Assert.AreEqual(12.5f, view.Rotation, 0.01f);
        Assert.AreEqual(0.75f, view.ClipOpacity, 0.01f);
        Assert.IsNotNull(lastEvent);

        // Out-of-bounds values clamp when AllowClipOutOfBounds is false (default)
        view.TargetX = 1200;
        view.TargetWidth = 400;
        Assert.IsTrue(view.TargetX + view.TargetWidth <= 1280);

        var tuple = view.BuildPositionTuple();
        Assert.AreEqual(view.TargetX, tuple.TargetX);
        Assert.AreEqual(view.TargetWidth, tuple.TargetWidth);
        Assert.AreEqual(12.5f, tuple.Rotation, 0.01f);
        Assert.AreEqual(0.75f, tuple.Opacity, 0.01f);

        var clip = ClipElementUI.CreateClip(0, 120, 0, labelText: "Placed");
        clip.TargetX = 10;
        clip.TargetY = 20;
        clip.TargetWidth = 300;
        clip.TargetHeight = 200;
        clip.Rotation = 5f;
        clip.Opacity = 0.9f;
        view.LoadFromClip(clip);
        Assert.AreEqual(10, view.TargetX);
        Assert.AreEqual(20, view.TargetY);
        Assert.AreEqual(300, view.TargetWidth);
        Assert.AreEqual(200, view.TargetHeight);
        Assert.AreEqual(5f, view.Rotation, 0.01f);
        Assert.AreEqual(0.9f, view.ClipOpacity, 0.01f);

        view.LoadFromClip(null);
        Assert.AreEqual(0, view.TargetX);
        Assert.AreEqual(1, view.TargetWidth);
    }

    [TestMethod]
    public void PreviewErrorView_AndClipAdapter_Work()
    {
        var errorView = new PreviewErrorView("Sample error");
        Assert.AreEqual("Sample error", ToolTipProperties.GetText(errorView));

        var previewWithError = new PreparedPreview(Guid.NewGuid(), null, "Frame failed", null, isCanvasPreview: false);
        var resolved = PreviewErrorView.GetView(previewWithError);
        Assert.IsInstanceOfType<PreviewErrorView>(resolved);

        var clip = ClipElementUI.CreateClip(0, 100, 2, labelText: "AdapterClip");
        clip.ShouldDisplayInUI = true;
        clip.TargetX = 10;
        clip.TargetY = 20;
        clip.TargetWidth = 300;
        clip.TargetHeight = 150;
        var adapter = new ClipElementUIInteractableAdapter(clip);
        Assert.AreEqual(clip.Id, adapter.Id);
        Assert.AreEqual("AdapterClip", adapter.DisplayName);
        Assert.AreEqual(2, adapter.Layer);
        Assert.IsTrue(adapter.IsVisible);
        Assert.IsTrue(adapter.IsVisibleAtFrame(0));

        adapter.LogicalRect = new InteractiveRect(50.4, 60.6, 200.2, 100.8);
        Assert.AreEqual(50, clip.TargetX);
        Assert.AreEqual(61, clip.TargetY);
        Assert.AreEqual(200, clip.TargetWidth);
        Assert.AreEqual(101, clip.TargetHeight);
    }
}
