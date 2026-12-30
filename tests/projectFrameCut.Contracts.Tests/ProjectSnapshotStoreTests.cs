using projectFrameCut.Render.RenderAPIBase.Project;
using System.Text.Json;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ProjectSnapshotStoreTests
{
    private static readonly JsonSerializerOptions Options = new();

    [TestMethod]
    public void DefaultUsesRootWhileLatestUsesCurrentSnapshotAndItsAssets()
    {
        using var project = new ProjectFiles();
        var saved = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options);
        var latest = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "latest");

        Assert.AreEqual("saved", saved.Timeline.Clips.Single().Name);
        Assert.AreEqual("saved-asset", saved.Assets.Single().AssetId);
        Assert.AreEqual("current", latest.Timeline.Clips.Single().Name);
        Assert.AreEqual("current-asset", latest.Assets.Single().AssetId);
    }

    [TestMethod]
    public void ExplicitSnapshotCanUseLegacySlotNames()
    {
        using var project = new ProjectFiles();
        var id = Guid.NewGuid();
        WriteState(Path.Combine(project.Root, "saveSlots", "slot_legacy"), id, "history");

        var result = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{id}");

        Assert.AreEqual("history", result.Timeline.Clips.Single().Name);
        Assert.AreEqual("history-asset", result.Assets.Single().AssetId);
    }

    [TestMethod]
    public void LatestUsesRootWhenItWasSavedAfterTheCurrentRecord()
    {
        using var project = new ProjectFiles();
        var newer = project.Record.UpdatedAtUtc.AddSeconds(10);
        File.SetLastWriteTimeUtc(Path.Combine(project.Root, "timeline.json"), newer);
        File.SetLastWriteTimeUtc(Path.Combine(project.Root, "assets.json"), newer);

        var latest = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "latest");

        Assert.AreEqual("saved", latest.Timeline.Clips.Single().Name);
        Assert.AreEqual("saved-asset", latest.Assets.Single().AssetId);
    }

    [TestMethod]
    public void LatestUsesRootWhenCurrentRecordIsClean()
    {
        using var project = new ProjectFiles();
        project.Info.NormallyExited = true;
        project.Record.IsDirty = false;
        File.WriteAllText(Path.Combine(project.Root, "saveSlots", "current-0.json"), JsonSerializer.Serialize(project.Record, Options));

        var latest = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "latest");

        Assert.AreEqual("saved", latest.Timeline.Clips.Single().Name);
        Assert.AreEqual("saved-asset", latest.Assets.Single().AssetId);
    }

    [TestMethod]
    public void LatestAndExplicitSnapshotDoNotSilentlyFallBack()
    {
        using var project = new ProjectFiles();
        Directory.Delete(Path.Combine(project.Root, "saveSlots", project.Record.SlotName), true);

        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "latest"));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{project.Record.SnapshotID}"));
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "snapshot:invalid"));
    }

    [TestMethod]
    public async Task ContentAddressedSnapshotReadsViaLatestAndLegacySlotNameAndRejectsMissingOrInvalidHash()
    {
        using var project = new ProjectFiles();
        var slotsRoot = Path.Combine(project.Root, "saveSlots");
        var id = Guid.NewGuid();
        var slotPath = Path.Combine(slotsRoot, "slot_manifest_legacy");
        var manifest = await ProjectSnapshotStore.WriteSlotAsync(slotsRoot, slotPath, new DraftStructureJSON
        {
            SnapshotID = id,
            Clips = [new ClipDraftDTO { Name = "cas-clip" }],
            SoundTracks = []
        }, [new AssetItem { AssetId = "cas-asset" }], Options);

        var record = new CurrentSnapshotRecord { Sequence = 2, UpdatedAtUtc = DateTime.UtcNow.AddSeconds(5), IsDirty = true, SnapshotID = id, SlotName = "slot_manifest_legacy" };
        File.WriteAllText(Path.Combine(slotsRoot, "current-1.json"), JsonSerializer.Serialize(record, Options));

        var latest = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, "latest");
        Assert.AreEqual("cas-clip", latest.Timeline.Clips.Single().Name);
        Assert.AreEqual("cas-asset", latest.Assets.Single().AssetId);

        var byId = ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{id}");
        Assert.AreEqual("cas-clip", byId.Timeline.Clips.Single().Name);
        Assert.AreEqual("cas-asset", byId.Assets.Single().AssetId);

        // Corrupt manifest with path traversal hash must fail.
        var manifestPath = Path.Combine(slotPath, ProjectSnapshotStore.ManifestFileName);
        var originalManifest = File.ReadAllText(manifestPath);
        manifest.ClipsListHash = "../escape";
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, Options));
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{id}"));

        // Missing object blob must fail without falling back.
        File.WriteAllText(manifestPath, originalManifest);
        var listHash = JsonSerializer.Deserialize<SnapshotManifest>(originalManifest, Options)!.ClipsListHash!;
        var listPath = Path.Combine(slotsRoot, ProjectSnapshotStore.ObjectsDirectoryName, listHash[..2], listHash + ".json");
        File.Delete(listPath);
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{id}"));
    }

    [TestMethod]
    public async Task CollectGarbageAbortsWhenAnotherManifestIsCorrupt()
    {
        using var project = new ProjectFiles();
        var slotsRoot = Path.Combine(project.Root, "saveSlots");
        var id = Guid.NewGuid();
        await ProjectSnapshotStore.WriteSlotAsync(slotsRoot, Path.Combine(slotsRoot, $"slot_{id}"), new DraftStructureJSON
        {
            SnapshotID = id,
            Clips = [new ClipDraftDTO { Name = "keep-me" }],
            SoundTracks = []
        }, [], Options);

        var corruptSlot = Path.Combine(slotsRoot, $"slot_{Guid.NewGuid()}");
        Directory.CreateDirectory(corruptSlot);
        File.WriteAllText(Path.Combine(corruptSlot, ProjectSnapshotStore.ManifestFileName), "{not-valid-json");

        var deleted = ProjectSnapshotStore.CollectGarbage(slotsRoot, Options);
        Assert.AreEqual(0, deleted);
        Assert.AreEqual("keep-me", ProjectSnapshotStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{id}").Timeline.Clips.Single().Name);
    }

    [TestMethod]
    public async Task HybridHistoryStoreReadsLatestPatchAndFallsBackToLegacySaveSlots()
    {
        using var project = new ProjectFiles();
        // Before migration (no history/index.sqlite), ReadForRender falls back cleanly to legacy saveSlots.
        var fallback = projectFrameCut.Editing.ProjectHistoryStore.ReadForRender(project.Root, project.Info, Options, "latest");
        Assert.AreEqual("current", fallback.Timeline.Clips.Single().Name);

        // Create a hybrid history index with a snapshot root and a child patch.
        var storage = new projectFrameCut.Editing.ProjectPersistenceService(project.Root);
        var history = new projectFrameCut.Editing.ProjectHistoryService(storage);
        history.OpenOrCreate();
        var clipId = Guid.NewGuid();
        var clips = new List<ClipDraftDTO> { new() { Id = clipId, Name = "snap-clip", Duration = 30 } };
        for (int i = 0; i < 8; i++)
            clips.Add(new ClipDraftDTO { Id = Guid.NewGuid(), Name = $"bg-{i}", StartFrame = (uint)(i * 100), Duration = 100, FilePath = $"asset/bg_{i}.mp4" });
        var snapState = new projectFrameCut.Editing.HistoryMaterializedState
        {
            Project = new projectFrameCut.Editing.HistoryProjectMetadata { ProjectName = "Hybrid", Settings = new ProjectSettingsSnapshot { Width = 1920, Height = 1080, FrameRate = 30 } },
            Timeline = new DraftStructureJSON { Clips = clips.ToArray(), SoundTracks = [], Duration = 900 },
            Assets = [new AssetItem { AssetId = "a1", Name = "a1.mp4" }],
            Resources = []
        };
        var n0 = (await history.CommitChangeAsync(Guid.Empty, snapState, new(ChangeReason: "init"), true))!;
        var patchState = snapState.DeepClone();
        patchState.Timeline.Clips[0].Name = "patch-clip";
        var n1 = (await history.CommitChangeAsync(n0.Id, patchState, new(ChangeReason: "rename"), true))!;
        Assert.AreEqual(projectFrameCut.Editing.HistoryNodeKinds.Patch, n1.Kind);

        var latest = projectFrameCut.Editing.ProjectHistoryStore.ReadForRender(project.Root, project.Info, Options, "latest");
        Assert.AreEqual("patch-clip", latest.Timeline.Clips.Single(c => c.Id == clipId).Name);
        var byId = projectFrameCut.Editing.ProjectHistoryStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{n1.Id}");
        Assert.AreEqual("patch-clip", byId.Timeline.Clips.Single(c => c.Id == clipId).Name);
        var byRoot = projectFrameCut.Editing.ProjectHistoryStore.ReadForRender(project.Root, project.Info, Options, $"snapshot:{n0.Id}");
        Assert.AreEqual("snap-clip", byRoot.Timeline.Clips.Single(c => c.Id == clipId).Name);
    }

    private static void WriteState(string path, Guid id, string name)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "timeline.json"), JsonSerializer.Serialize(new DraftStructureJSON
        {
            SnapshotID = id,
            Clips = [new ClipDraftDTO { Name = name }]
        }, Options));
        File.WriteAllText(Path.Combine(path, "assets.json"), JsonSerializer.Serialize(new[] { new AssetItem { AssetId = name + "-asset" } }, Options));
    }

    private sealed class ProjectFiles : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pjfc-source-" + Guid.NewGuid().ToString("N"));
        public ProjectJSONStructure Info { get; } = new() { NormallyExited = false };
        public CurrentSnapshotRecord Record { get; }

        public ProjectFiles()
        {
            WriteState(Root, Guid.NewGuid(), "saved");
            var id = Guid.NewGuid();
            Record = new() { Sequence = 1, UpdatedAtUtc = DateTime.UtcNow, IsDirty = true, SnapshotID = id, SlotName = $"slot_{id}" };
            WriteState(Path.Combine(Root, "saveSlots", Record.SlotName), id, "current");
            File.WriteAllText(Path.Combine(Root, "saveSlots", "current-0.json"), JsonSerializer.Serialize(Record, Options));
            File.SetLastWriteTimeUtc(Path.Combine(Root, "timeline.json"), Record.UpdatedAtUtc.AddMinutes(-1));
            File.SetLastWriteTimeUtc(Path.Combine(Root, "assets.json"), Record.UpdatedAtUtc.AddMinutes(-1));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
