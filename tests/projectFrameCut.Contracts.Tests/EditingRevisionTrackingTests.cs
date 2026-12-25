using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class EditingRevisionTrackingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    [TestMethod]
    public async Task DeferredSaveAdvancesRevisionAndSnapshotWithoutContentChange()
    {
        using var fixture = new EditingFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var client = host.ConnectGui("editor-a");

        var opened = await client.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        var applied = await client.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = TimelineJson(duration: 120),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
            AutoSave = false,
        });

        Assert.AreEqual(opened.State.Version.Revision + 1, applied.Revision);
        Assert.AreEqual(opened.State.Version.ContentRevision + 1, applied.ContentRevision);
        Assert.IsTrue(applied.IsDirty);

        EditingRevision persisted = await WaitForRevisionAdvanceAsync(client, applied.Revision);

        Assert.IsGreaterThan(applied.Revision, persisted.Revision);
        Assert.AreNotEqual(applied.SnapshotId, persisted.SnapshotId);
        Assert.AreEqual(applied.ContentRevision, persisted.ContentRevision);
        Assert.IsFalse(EditingRevision.HasExternalContentChange(applied, persisted));
    }

    [TestMethod]
    public async Task PreviewOnlyApplyDoesNotAdvanceContentRevision()
    {
        using var fixture = new EditingFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var client = host.ConnectGui("editor-a");

        var opened = await client.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        var preview = await client.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = TimelineJson(duration: 90),
            AssetsJson = opened.State.AssetsJson,
            NoSave = true,
            PreviewOnly = true,
        });

        Assert.IsGreaterThan(opened.State.Version.Revision, preview.Revision);
        Assert.AreEqual(opened.State.Version.ContentRevision, preview.ContentRevision);
        Assert.IsFalse(EditingRevision.HasExternalContentChange(opened.State.Version, preview));
    }

    [TestMethod]
    public async Task PureSaveAdvancesRevisionAndClearsDirtyWithoutContentChange()
    {
        using var fixture = new EditingFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var client = host.ConnectGui("editor-a");

        var opened = await client.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        var applied = await client.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = TimelineJson(duration: 150),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
            AutoSave = false,
            Change = new() { ChangeReason = "DurationChanged" },
        });

        var saved = await client.SaveProjectAsync(new() { State = null, NoSlot = true });

        Assert.IsGreaterThan(applied.Revision, saved.Revision);
        Assert.AreNotEqual(applied.SnapshotId, saved.SnapshotId);
        Assert.IsFalse(saved.IsDirty);
        Assert.AreEqual(applied.ContentRevision, saved.ContentRevision);
        Assert.IsFalse(EditingRevision.HasExternalContentChange(applied, saved));
    }

    [TestMethod]
    public async Task SecondClientMutationsAdvanceContentRevision()
    {
        using var fixture = new EditingFixture(seedAsset: true);
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var clientA = host.ConnectGui("editor-a");
        await using var clientB = host.ConnectGui("editor-b");

        var opened = await clientA.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        var baseline = opened.State.Version;

        var afterApply = await clientB.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = TimelineJson(duration: 60),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
        });
        Assert.IsTrue(EditingRevision.HasExternalContentChange(baseline, afterApply));
        baseline = afterApply;

        var editResponse = await clientB.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetSettings,
            ParametersJson = "{\"WidthPixels\":1280,\"HeightPixels\":720}",
            SessionId = baseline.SessionId,
            ExpectedRevision = baseline.Revision,
        });
        Assert.IsTrue(EditingRevision.HasExternalContentChange(baseline, editResponse.State.Version));
        baseline = editResponse.State.Version;

        // Persist a snapshot so Undo has a previous snapshot to navigate to.
        var saved = await clientB.SaveProjectAsync(new() { State = null, NoSlot = false });
        Assert.IsFalse(EditingRevision.HasExternalContentChange(baseline, saved));
        baseline = saved;

        var afterUndo = await clientB.UndoAsync();
        Assert.IsTrue(afterUndo.Changed);
        Assert.IsTrue(EditingRevision.HasExternalContentChange(baseline, afterUndo));
        baseline = afterUndo;

        var assetResponse = await clientB.ManageAssetsAsync(new()
        {
            Operation = AssetLibraryOperation.Rename,
            Project = true,
            AssetId = "asset-1",
            Name = "renamed-asset",
        });
        Assert.IsNotNull(assetResponse.Version);
        Assert.IsTrue(EditingRevision.HasExternalContentChange(baseline, assetResponse.Version));
    }

    [TestMethod]
    public async Task ExpectedRevisionToleratesDeferredSaveButRejectsStaleContentRevision()
    {
        using var fixture = new EditingFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var client = host.ConnectGui("editor-a");

        var opened = await client.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        var applied = await client.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = TimelineJson(duration: 180),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
            AutoSave = false,
        });

        EditingRevision persisted = await WaitForRevisionAdvanceAsync(client, applied.Revision);
        Assert.IsGreaterThan(applied.Revision, persisted.Revision);

        // Using the pre-save revision should succeed because ContentRevision did not change.
        var ok = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetSettings,
            ParametersJson = "{\"WidthPixels\":1280,\"HeightPixels\":720}",
            SessionId = applied.SessionId,
            ExpectedRevision = applied.Revision,
        });
        Assert.IsGreaterThan(persisted.ContentRevision, ok.State.Version.ContentRevision);

        // Using a revision from before that content edit must still fail with VersionConflict.
        var conflict = await Assert.ThrowsExactlyAsync<RenderRpcException>(async () =>
            await client.ExecuteProjectEditAsync(new()
            {
                Kind = ProjectEditKind.SetSettings,
                ParametersJson = "{\"WidthPixels\":800,\"HeightPixels\":600}",
                SessionId = applied.SessionId,
                ExpectedRevision = persisted.Revision,
            }));
        Assert.AreEqual(RenderErrorCode.VersionConflict, conflict.Error.Code);
    }

    [TestMethod]
    public void HasExternalContentChangeHandlesEdgeCasesAndProtobufRoundTrip()
    {
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var snap1 = Guid.NewGuid();
        var snap2 = Guid.NewGuid();

        var current = new EditingRevision
        {
            SessionId = sessionA,
            Revision = 10,
            ContentRevision = 5,
            SnapshotId = snap1,
            IsDirty = true,
            Resumed = false,
        };

        // Null current or different session => external change.
        Assert.IsTrue(EditingRevision.HasExternalContentChange(null, current));
        Assert.IsTrue(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionB, Revision = 1, ContentRevision = 1, SnapshotId = snap1,
        }));

        // Same or older revision => no change.
        Assert.IsFalse(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 10, ContentRevision = 6, SnapshotId = snap2,
        }));
        Assert.IsFalse(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 9, ContentRevision = 6, SnapshotId = snap2,
        }));

        // Resumed worker with same snapshot => no change, different snapshot => external change.
        Assert.IsFalse(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 999, ContentRevision = 999, SnapshotId = snap1, Resumed = true,
        }));
        Assert.IsTrue(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 999, ContentRevision = 999, SnapshotId = snap2, Resumed = true,
        }));

        // Legacy server without ContentRevision falls back to SnapshotId comparison.
        Assert.IsFalse(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 11, ContentRevision = 0, SnapshotId = snap1,
        }));
        Assert.IsTrue(EditingRevision.HasExternalContentChange(current, new()
        {
            SessionId = sessionA, Revision = 11, ContentRevision = 0, SnapshotId = snap2,
        }));

        // Protobuf round-trip preserves ContentRevision and Resumed.
        var payload = new EditingRevision
        {
            SessionId = sessionA,
            Revision = 42,
            SnapshotId = snap2,
            IsDirty = true,
            Changed = true,
            ContentRevision = 17,
            Resumed = true,
        };
        var decoded = RenderRpcSerializer.Deserialize<EditingRevision>(RenderRpcSerializer.Serialize(payload));
        Assert.AreEqual(payload.SessionId, decoded.SessionId);
        Assert.AreEqual(payload.Revision, decoded.Revision);
        Assert.AreEqual(payload.SnapshotId, decoded.SnapshotId);
        Assert.AreEqual(payload.IsDirty, decoded.IsDirty);
        Assert.AreEqual(payload.Changed, decoded.Changed);
        Assert.AreEqual(payload.ContentRevision, decoded.ContentRevision);
        Assert.AreEqual(payload.Resumed, decoded.Resumed);
    }

    private static async Task<EditingRevision> WaitForRevisionAdvanceAsync(EditingClient client, long minExclusiveRevision)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var rev = await client.GetRevisionAsync();
            if (rev.Revision > minExclusiveRevision) return rev;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for revision to advance beyond {minExclusiveRevision}.");
        throw new InvalidOperationException();
    }

    private static string TimelineJson(uint duration) => JsonSerializer.Serialize(new DraftStructureJSON
    {
        SnapshotID = Guid.Empty,
        Clips = [],
        SoundTracks = [],
        Duration = duration,
    }, JsonOptions);

    private sealed class EditingFixture : IDisposable
    {
        public string BaseDir { get; } = Path.Combine(Path.GetTempPath(), $"pjfc-rev-test-{Guid.NewGuid():N}");
        public string Root { get; }
        public string UserDataRoot { get; }

        public EditingFixture(bool seedAsset = false)
        {
            Root = Path.Combine(BaseDir, "project.pjfc");
            UserDataRoot = Path.Combine(BaseDir, "userdata");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(UserDataRoot);
            var snapshotId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(Root, "project.pjfc"), JsonSerializer.Serialize(new ProjectJSONStructure
            {
                ProjectName = "RevisionTest",
                ProjectUniqueId = Guid.NewGuid(),
                RelativeWidth = 1920,
                RelativeHeight = 1080,
                TargetFrameRate = 30,
                NormallyExited = true,
                LastSnapshotID = snapshotId,
            }, JsonOptions));
            var slotDir = Path.Combine(Root, "saveSlots", $"slot_{snapshotId}");
            Directory.CreateDirectory(slotDir);
            var timeline = JsonSerializer.Serialize(new DraftStructureJSON
            {
                SnapshotID = snapshotId,
                Clips = [],
                SoundTracks = [],
                Duration = 30,
            }, JsonOptions);
            var assets = seedAsset
                ? JsonSerializer.Serialize(new[]
                {
                    new AssetItem { AssetId = "asset-1", Name = "initial", Path = "asset/asset-1.txt", AssetType = AssetType.Other }
                }, JsonOptions)
                : "[]";
            if (seedAsset)
            {
                Directory.CreateDirectory(Path.Combine(Root, "asset"));
                File.WriteAllText(Path.Combine(Root, "asset", "asset-1.txt"), "hello");
            }
            File.WriteAllText(Path.Combine(Root, "timeline.json"), timeline);
            File.WriteAllText(Path.Combine(Root, "assets.json"), assets);
            File.WriteAllText(Path.Combine(slotDir, "timeline.json"), timeline);
            File.WriteAllText(Path.Combine(slotDir, "assets.json"), assets);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(BaseDir)) Directory.Delete(BaseDir, recursive: true); } catch { }
        }
    }
}
