using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class TimelineProjectEditorTests
{
    private static TempProject CreateEditor() => new();

    [TestMethod]
    public void UpsertListOrderMovePatchAndDeleteWork()
    {
        using var fixture = CreateEditor();
        var editor = fixture.Editor;
        var c1 = new ClipDraftDTO { Id = Guid.NewGuid(), Name = "Late", LayerIndex = 1, StartFrame = 0, SubLayerIndex = 0, Duration = 10 };
        var c2 = new ClipDraftDTO { Id = Guid.NewGuid(), Name = "EarlySub1", LayerIndex = 0, StartFrame = 10, SubLayerIndex = 1, Duration = 10 };
        var c3 = new ClipDraftDTO { Id = Guid.NewGuid(), Name = "EarlySub0", LayerIndex = 0, StartFrame = 10, SubLayerIndex = 0, Duration = 10 };

        editor.UpsertClip(c1);
        editor.UpsertClip(c2);
        editor.UpsertClip(c3);

        CollectionAssert.AreEqual(
            new[] { c3.Id, c2.Id, c1.Id },
            editor.ListClips().Select(c => c.Id).ToArray());

        editor.MoveClip(c1.Id.ToString(), layerIndex: 0, startFrame: 0, subLayerIndex: 2);
        Assert.AreEqual(c1.Id, editor.ListClips()[0].Id);
        Assert.AreEqual(2u, editor.GetClip(c1.Id.ToString()).SubLayerIndex);

        editor.PatchClip(c1.Id.ToString(), new Dictionary<string, object?> { ["Name"] = "Updated" });
        Assert.AreEqual("Updated", editor.GetClip(c1.Id.ToString()).Name);

        Assert.IsTrue(editor.DeleteClip(c2.Id.ToString()));
        Assert.IsFalse(editor.DeleteClip(c2.Id.ToString()));
        Assert.ThrowsExactly<KeyNotFoundException>(() => editor.GetClip(c2.Id.ToString()));
    }

    [TestMethod]
    public void AddReplaceAndRemoveEffectsOnClip()
    {
        using var fixture = CreateEditor();
        var editor = fixture.Editor;
        var clip = new ClipDraftDTO { Id = Guid.NewGuid(), Name = "FX", Duration = 30 };
        editor.UpsertClip(clip);

        var added = editor.AddOrReplaceEffect(clip.Id.ToString(), new EffectAndMixtureJSONStructure
        {
            TypeName = "Blur",
            Name = "",
        });
        Assert.AreEqual("Blur", added.Name);
        Assert.HasCount(1, editor.GetClip(clip.Id.ToString()).Effects!);

        editor.AddOrReplaceEffect(clip.Id.ToString(), new EffectAndMixtureJSONStructure
        {
            TypeName = "Blur",
            Name = "Blur",
            Id = "blur-2",
        });
        Assert.HasCount(1, editor.GetClip(clip.Id.ToString()).Effects!);
        Assert.AreEqual("blur-2", editor.GetClip(clip.Id.ToString()).Effects![0].Id);

        Assert.IsTrue(editor.RemoveEffect(clip.Id.ToString(), "blur-2"));
        Assert.IsFalse(editor.RemoveEffect(clip.Id.ToString(), "blur-2"));
        Assert.HasCount(0, editor.GetClip(clip.Id.ToString()).Effects!);
    }

    private sealed class TempProject : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pjfc-tpe-" + Guid.NewGuid().ToString("N"));
        public TimelineProjectEditor Editor { get; }

        public TempProject()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(
                Path.Combine(Root, "project.pjfc"),
                JsonSerializer.Serialize(new ProjectJSONStructure { TargetFrameRate = 30, RelativeWidth = 1920, RelativeHeight = 1080 }, TimelineProjectWorkspace.JsonOptions));
            File.WriteAllText(
                Path.Combine(Root, "timeline.json"),
                JsonSerializer.Serialize(new DraftStructureJSON { Clips = [], SoundTracks = [] }, TimelineProjectWorkspace.JsonOptions));
            File.WriteAllText(Path.Combine(Root, "assets.json"), "[]");
            Editor = new TimelineProjectEditor(TimelineProjectWorkspace.Load(Root, new EditingEffectRuntime()));
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
