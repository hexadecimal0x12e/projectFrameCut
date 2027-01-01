using System.IO.Compression;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectHistoryServiceTests
{
    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static HistoryMaterializedState MakeState(string clipName, uint duration = 30, string? assetName = null, List<ResourceHistoryEntry>? resources = null, long resRev = 0)
    {
        var clipId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var clips = new List<ClipDraftDTO>
        {
            new() { Id = clipId, Name = clipName, Duration = duration }
        };
        // Include unchanged background clips so single-clip diffs stay well below the 80% full-snapshot threshold.
        for (int i = 0; i < 8; i++)
        {
            clips.Add(new ClipDraftDTO
            {
                Id = Guid.Parse($"22222222-2222-2222-2222-22222222220{i}"),
                Name = $"BackgroundClip-{i}",
                StartFrame = (uint)(i * 100),
                Duration = 100,
                FilePath = $"asset/background_{i}.mp4"
            });
        }
        var draft = new DraftStructureJSON
        {
            Clips = clips.ToArray(),
            SoundTracks = [],
            MutedTracks = [],
            Duration = Math.Max(duration, 900u),
            AudioDuration = 0,
            ProjectSettings = new ProjectSettingsSnapshot { Width = 1920, Height = 1080, FrameRate = 30 }
        };
        var assets = assetName is null ? [] : new List<AssetItem> { new() { AssetId = "asset-1", Name = assetName, Path = "asset/a.mp4" } };
        return new HistoryMaterializedState
        {
            Project = new HistoryProjectMetadata { ProjectName = "Test", Settings = HistoryProjectMetadata.CloneSettings(draft.ProjectSettings) },
            Timeline = draft,
            Assets = assets,
            Resources = resources ?? [],
            ResourceRevision = resRev
        };
    }

    [TestMethod]
    public async Task HybridHistoryUsesDateFoldersSqliteIndexAndTriggersSnapshotsAt100Patches2HoursAndBranch()
    {
        using var dir = new TempDir();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.Zero));
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage, clock);
        history.OpenOrCreate();

        // 1. Initial node -> full snapshot
        var n0 = await history.CommitChangeAsync(Guid.Empty, MakeState("v0"), new(ChangeReason: "init", RpcDomain: HistoryDomains.Timeline, RpcOperation: "Init"), true);
        Assert.IsNotNull(n0);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, n0.Kind);
        Assert.AreEqual(HistorySnapshotReasons.Initial, n0.SnapshotReason);
        Assert.IsTrue(File.Exists(Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName)));
        Assert.IsTrue(File.Exists(ProjectHistoryPatchCodec.ResolveAbsolutePath(storage.HistoryRoot, n0.RelativePath)));
        StringAssert.Matches(n0.RelativePath, new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}/\d{2}/snapshot_.*\.json$"));

        // 2. Next 99 edits -> patches
        var prev = n0.Id;
        HistoryIndexNode? nodeAt50 = null;
        for (int i = 1; i <= 99; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            var n = await history.CommitChangeAsync(prev, MakeState($"v{i}", duration: (uint)(30 + i)),
                new(ChangeReason: $"edit-{i}", RpcDomain: HistoryDomains.Timeline, RpcOperation: "ExecuteProjectEdit.PatchClip"), true);
            Assert.IsNotNull(n);
            Assert.AreEqual(HistoryNodeKinds.Patch, n.Kind, $"Expected patch at step {i}");
            StringAssert.Matches(n.RelativePath, new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}/\d{2}/patch_.*\.json$"));
            prev = n.Id;
            if (i == 50) nodeAt50 = n;
        }

        // 3. 100th step -> periodic_count full snapshot and resets both counters
        clock.Advance(TimeSpan.FromSeconds(10));
        var n100 = await history.CommitChangeAsync(prev, MakeState("v100", duration: 130),
            new(ChangeReason: "edit-100", RpcDomain: HistoryDomains.Timeline, RpcOperation: "ExecuteProjectEdit.PatchClip"), true);
        Assert.IsNotNull(n100);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, n100.Kind);
        Assert.AreEqual(HistorySnapshotReasons.PeriodicCount, n100.SnapshotReason);
        Assert.AreEqual(0, history.Database!.ReadStateMeta().PatchesSinceSnapshot);

        // 4. Advance 2 hours -> periodic_time full snapshot and resets both counters
        clock.Advance(TimeSpan.FromHours(2));
        var nTime = await history.CommitChangeAsync(n100.Id, MakeState("v-after-2h", duration: 131),
            new(ChangeReason: "edit-2h", RpcDomain: HistoryDomains.Timeline, RpcOperation: "ExecuteProjectEdit.PatchClip"), true);
        Assert.IsNotNull(nTime);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, nTime.Kind);
        Assert.AreEqual(HistorySnapshotReasons.PeriodicTime, nTime.SnapshotReason);
        Assert.AreEqual(0, history.Database!.ReadStateMeta().PatchesSinceSnapshot);

        // 5. Branch divergence from nodeAt50 (already has child) -> immediately creates full snapshot
        clock.Advance(TimeSpan.FromMinutes(1));
        var nBranch = await history.CommitChangeAsync(nodeAt50!.Id, MakeState("v50-branch", duration: 999),
            new(ChangeReason: "branch", RpcDomain: HistoryDomains.Timeline, RpcOperation: "ExecuteProjectEdit.PatchClip"), true);
        Assert.IsNotNull(nBranch);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, nBranch.Kind);
        Assert.AreEqual(HistorySnapshotReasons.BranchDivergence, nBranch.SnapshotReason);
        Assert.AreEqual(0, history.Database!.ReadStateMeta().PatchesSinceSnapshot);

        // 6. Verify reconstruction matches exactly for all key nodes
        Assert.AreEqual("v0", history.MaterializeState(n0.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("v50", history.MaterializeState(nodeAt50.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("v100", history.MaterializeState(n100.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("v-after-2h", history.MaterializeState(nTime.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("v50-branch", history.MaterializeState(nBranch.Id, useCache: false).Timeline.Clips[0].Name);

        // 7. No legacy saveSlots created
        Assert.IsFalse(Directory.Exists(storage.SlotsRoot));
        Assert.IsFalse(File.Exists(Path.Combine(dir.Path, ProjectJSONStructure.SnapshotMappingFileName)));
    }

    [TestMethod]
    public async Task RollingMemoryCacheAcceleratesRecentUndoAndSupportsDynamicCapacity()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage, initialCacheCapacity: ProjectHistoryService.DefaultMemorySnapshotCacheCapacity);
        history.OpenOrCreate();

        var ids = new List<Guid>();
        var prev = Guid.Empty;
        for (int i = 0; i < 15; i++)
        {
            var node = await history.CommitChangeAsync(prev, MakeState($"state-{i}", duration: (uint)(10 + i)),
                new(ChangeReason: $"s{i}", RpcDomain: HistoryDomains.Timeline, RpcOperation: "Patch"), true);
            ids.Add(node!.Id);
            prev = node.Id;
        }

        Assert.AreEqual(10, history.MemoryCacheCount);
        var hitsBefore = history.MemoryCacheHits;
        // Last 10 versions (indices 5..14) must hit L1 memory cache.
        for (int i = 14; i >= 5; i--)
        {
            var st = history.MaterializeState(ids[i]);
            Assert.AreEqual($"state-{i}", st.Timeline.Clips[0].Name);
        }
        Assert.AreEqual(hitsBefore + 10, history.MemoryCacheHits);

        // Older version (index 0) misses cache and still reconstructs accurately.
        var missesBefore = history.MemoryCacheMisses;
        Assert.AreEqual("state-0", history.MaterializeState(ids[0]).Timeline.Clips[0].Name);
        Assert.AreEqual(missesBefore + 1, history.MemoryCacheMisses);

        // Shrink capacity to 3 -> immediately evicts extras.
        history.SetMemoryCacheCapacity(3);
        Assert.AreEqual(3, history.MemoryCacheCount);

        // Disable cache (0) -> empties cache.
        history.SetMemoryCacheCapacity(0);
        Assert.AreEqual(0, history.MemoryCacheCount);
    }

    [TestMethod]
    public async Task EditingProtocolRejectsRemovedDeleteSnapshotAndSupportsConfigureHistoryCache()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        var opened = await client.OpenProjectAsync(new()
        {
            ProjectRoot = projectRoot,
            HistoryMemoryCacheCapacity = 5
        });
        Assert.IsFalse(opened.NeedsHistoryMigration);

        // Old DeleteSnapshot opcode (1012) must return Unsupported.
        var resp = await client.DispatchAsync(new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            ClientId = "tester",
            OperationCode = 1012,
            Payload = RenderRpcSerializer.Serialize(new EditingSnapshotRequest())
        });
        Assert.IsNotNull(resp.Error);
        Assert.AreEqual(RenderErrorCode.Unsupported, resp.Error.Code);

        // ConfigureHistoryCache succeeds for valid values and fails out of range.
        await client.ConfigureHistoryCacheAsync(12);
        var ex = await Assert.ThrowsExactlyAsync<RenderRpcException>(async () => await client.ConfigureHistoryCacheAsync(201));
        Assert.AreEqual(RenderErrorCode.InvalidRequest, ex.Error.Code);
    }

    [TestMethod]
    public async Task ProjectResourceHistoryArchivesReplacedDeletedAndPreviewFilesAndSupportsBranchSwitch()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        var userData = Path.Combine(dir.Path, "userdata");
        Directory.CreateDirectory(userData);
        await using var host = new EditingServerHost(projectRoot, userData);
        await using var client = host.ConnectGui("tester");
        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot });
        var resClient = new ProjectResourceClient(client);

        // Opt in to project resource library history (disabled by default)
        var initialStatus = await resClient.GetHistoryStatusAsync("project");
        Assert.IsFalse(initialStatus.Enabled);
        var enabledStatus = await resClient.SetHistoryEnabledAsync("project", enabled: true);
        Assert.IsTrue(enabledStatus.Enabled);

        // Import resource v1 into project scope
        var pkgV1 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV1", "desc",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":1}"u8.ToArray() });
        var rec1 = await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV1", Description = "desc" }, pkgV1);
        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        var resHistoryRoot = ResourceHistoryService.BuildHistoryRoot(ProjectResourceService.GetProjectResourcesRoot(projectRoot));
        var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
        var nodeImport = db.ReadStateMeta().CurrentNodeId;
        Assert.AreEqual(HistoryNodeKinds.Mapping, db.GetNode(nodeImport)!.Kind);
        Assert.AreNotEqual(Guid.Empty, db.GetNode(nodeImport)!.ResourceHistoryNodeId);

        // Replace resource with v2 -> old v1 moved into resources/ResourceDatabase/history/files/
        var pkgV2 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV2", "desc2",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":2}"u8.ToArray() });
        var rec2 = await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV2", Description = "desc2", ReplaceId = rec1.Id }, pkgV2);
        var nodeReplaceV2 = db.ReadStateMeta().CurrentNodeId;
        Assert.AreEqual(HistoryNodeKinds.Mapping, db.GetNode(nodeReplaceV2)!.Kind);
        Assert.IsTrue(Directory.Exists(Path.Combine(resHistoryRoot, "files")));
        Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(resHistoryRoot, "files"), "*", SearchOption.AllDirectories).Any());

        // Set preview PNG v1 then overwrite with preview PNG v2
        byte[] png1 = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01];
        byte[] png2 = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x02];
        await resClient.SetPreviewAsync("project", rec2.Id, png1);
        await resClient.SetPreviewAsync("project", rec2.Id, png2);
        var nodePreviewV2 = db.ReadStateMeta().CurrentNodeId;

        // Undo preview overwrite -> png1 restored
        await client.UndoAsync();
        var restoredPng1 = await resClient.GetPreviewAsync("project", rec2.Id);
        CollectionAssert.AreEqual(png1, restoredPng1);

        // Undo back to v1 import (skipping setPreview v1 -> replace v2)
        await client.RestoreSnapshotAsync(nodeImport);
        var v1Bytes = await resClient.DownloadPackageAsync("project", rec1.Id);
        var v1Pkg = ProjectResourceClient.ReadPackage(v1Bytes);
        Assert.AreEqual("{\"v\":1}", System.Text.Encoding.UTF8.GetString(v1Pkg.Files[ProjectResourceKinds.TextStylePayload]));

        // Branch from v1 by replacing with v3 (creates a mapping node branching from v1)
        var pkgV3 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV3", "desc3",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":3}"u8.ToArray() });
        await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV3", Description = "desc3", ReplaceId = rec1.Id }, pkgV3);
        var nodeV3 = db.ReadStateMeta().CurrentNodeId;
        Assert.AreEqual(HistoryNodeKinds.Mapping, db.GetNode(nodeV3)!.Kind);
        Assert.AreEqual(nodeImport, db.GetNode(nodeV3)!.ParentId);

        // Restore back to v2 branch -> v2 bytes intact
        await client.RestoreSnapshotAsync(nodeReplaceV2);
        var v2Pkg = ProjectResourceClient.ReadPackage(await resClient.DownloadPackageAsync("project", rec1.Id));
        Assert.AreEqual("{\"v\":2}", System.Text.Encoding.UTF8.GetString(v2Pkg.Files[ProjectResourceKinds.TextStylePayload]));

        // Delete resource -> moved into ResourceDatabase/history/files/, Undo restores it
        await resClient.MutateAsync("project", new ProjectResourceMutation { Action = "deleteResource", Id = rec1.Id });
        var pageAfterDelete = await resClient.QueryAsync(new ProjectResourceQuery { Scope = "project" });
        Assert.AreEqual(0, pageAfterDelete.Total);
        await client.UndoAsync();
        var pageAfterUndo = await resClient.QueryAsync(new ProjectResourceQuery { Scope = "project" });
        Assert.AreEqual(1, pageAfterUndo.Total);
        Assert.AreEqual("StyleV2", pageAfterUndo.Items[0].Name);

        // Global scope resource mutation does NOT create a project history node
        var nodeCountBeforeGlobal = db.GetNodeCount();
        await resClient.UploadAsync(new() { Scope = "global", Kind = ProjectResourceKinds.TextStyle, Name = "GlobalStyle", Description = "g" }, pkgV1);
        Assert.AreEqual(nodeCountBeforeGlobal, db.GetNodeCount());
    }

    [TestMethod]
    public async Task LegacySaveSlotsAutoMigrateToHistoryAndMoveToProjectCachePaths()
    {
        using var dir = new TempDir();
        var projectRoot = Path.Combine(dir.Path, "LegacyProject.pjfc");
        Directory.CreateDirectory(projectRoot);
        var cacheRoot = Path.Combine(dir.Path, "CacheRoot");
        ProjectCachePaths.Configure(cacheRoot, Path.Combine(dir.Path, "userdata"), overrideRoot: true);
        ProjectCachePaths.Forget(projectRoot, releasePinned: true);
        try
        {
            var idRoot = Guid.CreateVersion7();
            var idA = Guid.CreateVersion7();
            var idB = Guid.CreateVersion7();
            var project = new ProjectJSONStructure
            {
                ProjectUniqueId = Guid.CreateVersion7(),
                ProjectName = "LegacyMigrateTest",
                LastSnapshotID = idA,
                NormallyExited = true
            };
            File.WriteAllText(Path.Combine(projectRoot, "project.pjfc"), ProjectPersistenceService.Encode(project));
            WriteLegacySlot(projectRoot, idRoot, Guid.Empty, "init");
            WriteLegacySlot(projectRoot, idA, idRoot, "branchA");
            WriteLegacySlot(projectRoot, idB, idRoot, "branchB");
            File.WriteAllText(Path.Combine(projectRoot, "timeline.json"), File.ReadAllText(Path.Combine(projectRoot, "saveSlots", $"slot_{idA}", "timeline.json")));
            File.WriteAllText(Path.Combine(projectRoot, "assets.json"), "[]");

            var progressEvents = new List<HistoryMigrationStatus>();
            var progress = new Progress<HistoryMigrationStatus>(s => progressEvents.Add(s));
            var status = await ProjectHistoryMigration.MigrateAsync(projectRoot, progress: progress);

            Assert.IsTrue(status.IsCompleted);
            Assert.AreEqual("completed", status.Phase);
            Assert.AreEqual(3, status.CompletedSlots);
            Assert.AreEqual(3, status.VerifiedSlots);
            Assert.IsFalse(Directory.Exists(Path.Combine(projectRoot, "saveSlots")));
            Assert.IsTrue(Directory.Exists(status.TempBackupPath));
            Assert.IsTrue(ProjectCachePaths.IsUnder(status.TempBackupPath, ProjectCachePaths.GetRoot(projectRoot)));

            var db = new ProjectHistoryIndexDatabase(Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName), readOnly: true);
            Assert.AreEqual("migrated", db.ReadMeta(ProjectHistoryIndexDatabase.MetaMigrationState));
            Assert.AreEqual(status.TempBackupPath, db.ReadMeta(ProjectHistoryIndexDatabase.MetaMigrationTempPath));
            Assert.AreEqual(3, db.GetNodeCount());
        }
        finally
        {
            ProjectCachePaths.Forget(projectRoot, releasePinned: true);
        }
    }

    [TestMethod]
    public async Task OfflineDeleteSnapshotsRebasesChildrenAndRebuildHistoryRestoresIndex()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var n0 = (await history.CommitChangeAsync(Guid.Empty, MakeState("n0", 10), new(ChangeReason: "n0"), true))!;
        var n1 = (await history.CommitChangeAsync(n0.Id, MakeState("n1", 20), new(ChangeReason: "n1"), true))!;
        var n2 = (await history.CommitChangeAsync(n1.Id, MakeState("n2", 30), new(ChangeReason: "n2"), true))!;
        Assert.AreEqual(HistoryNodeKinds.Patch, n1.Kind);
        Assert.AreEqual(HistoryNodeKinds.Patch, n2.Kind);

        // Delete middle patch n1 -> n2 must be rebased to a full snapshot so it stays readable.
        history.DeleteNodesOffline([n1.Id], currentId: n2.Id);
        Assert.IsNull(history.GetNode(n1.Id));
        var n2After = history.GetNode(n2.Id)!;
        Assert.AreEqual(HistoryNodeKinds.Snapshot, n2After.Kind);
        Assert.AreEqual("n2", history.MaterializeState(n2.Id, useCache: false).Timeline.Clips[0].Name);

        // Delete index.sqlite and rebuild purely from JSON files.
        File.Delete(Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName));
        var rebuiltDb = new ProjectHistoryIndexDatabase(storage.HistoryRoot);
        var count = rebuiltDb.RebuildFromFiles(n2.Id);
        Assert.AreEqual(2, count);
        Assert.IsNotNull(rebuiltDb.GetNode(n0.Id));
        Assert.IsNotNull(rebuiltDb.GetNode(n2.Id));
    }

    [TestMethod]
    public async Task ProjectManagementCloneRebasesHistoryPathsAndUpdatesHashes()
    {
        using var dir = new TempDir();
        var projectsRoot = Path.Combine(dir.Path, "projects");
        Directory.CreateDirectory(projectsRoot);
        var service = new ProjectManagementService(projectsRoot);
        var created = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.CreateProject, new ProjectManagementRequest
        {
            Name = "SourceProject",
            ProjectJson = ProjectPersistenceService.Encode(new ProjectJSONStructure { ProjectUniqueId = Guid.CreateVersion7(), ProjectName = "SourceProject" }),
            TimelineJson = ProjectPersistenceService.Encode(new DraftStructureJSON()),
            AssetsJson = "[]",
        });

        var storage = new ProjectPersistenceService(created.LocalPath);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();
        var assetPath = Path.Combine(created.LocalPath, "asset", "clip.mp4");
        var state = MakeState("Video");
        state.Timeline.Clips[0].FilePath = assetPath;
        state.Assets = [new AssetItem { AssetId = "a1", Name = "clip.mp4", Path = assetPath }];
        var node = (await history.CommitChangeAsync(Guid.Empty, state, new(ChangeReason: "with-path"), false))!;
        var project = storage.ReadProject();
        project.LastSnapshotID = node.Id;
        await storage.WriteProjectAsync(project);

        var cloned = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.CloneProject, new ProjectManagementRequest
        {
            ProjectId = created.Id,
            Name = "ClonedProject",
        });

        var clonedRead = ProjectHistoryStore.ReadForRender(cloned.LocalPath, new(), ProjectPersistenceService.Options, $"snapshot:{node.Id}");
        var expectedPath = Path.Combine(cloned.LocalPath, "asset", "clip.mp4");
        Assert.AreEqual(expectedPath, clonedRead.Timeline.Clips[0].FilePath);
        Assert.AreEqual(expectedPath, clonedRead.Assets[0].Path);
    }

    [TestMethod]
    public async Task CorruptSqliteIndexAutoRebuildsFromAccessibleHistoryFiles()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var n0 = (await history.CommitChangeAsync(Guid.Empty, MakeState("s0", 30), new(ChangeReason: "init"), true))!;
        var n1 = (await history.CommitChangeAsync(n0.Id, MakeState("s1", 45), new(ChangeReason: "edit-1"), true))!;
        var n2 = (await history.CommitChangeAsync(n1.Id, MakeState("s2", 60), new(ChangeReason: "edit-2"), true))!;
        Assert.AreEqual(HistoryNodeKinds.Patch, n1.Kind);
        history.ReleaseDatabase();

        // Corrupt index.sqlite with garbage bytes.
        var dbPath = Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName);
        File.WriteAllText(dbPath, "NOT A VALID SQLITE DATABASE!!!");

        // Reopen in read-write mode -> should quarantine corrupt db and auto-rebuild from JSON files.
        var recovered = new ProjectHistoryService(storage);
        recovered.OpenOrCreate(readOnly: false, preferredCurrentId: n2.Id);
        Assert.IsTrue(recovered.HasDatabase);
        Assert.IsTrue(Directory.GetFiles(storage.HistoryRoot, "index.sqlite.corrupt.*").Length >= 1);
        Assert.IsNotNull(recovered.GetNode(n0.Id));
        Assert.IsNotNull(recovered.GetNode(n1.Id));
        Assert.IsNotNull(recovered.GetNode(n2.Id));
        Assert.AreEqual("s0", recovered.MaterializeState(n0.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("s1", recovered.MaterializeState(n1.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual("s2", recovered.MaterializeState(n2.Id, useCache: false).Timeline.Clips[0].Name);
        Assert.AreEqual(n2.Id, recovered.Database!.ReadStateMeta().CurrentNodeId);
        recovered.ReleaseDatabase();
    }

    [TestMethod]
    public async Task MissingSqliteIndexWithExistingHistoryFilesAutoRebuilds()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var n0 = (await history.CommitChangeAsync(Guid.Empty, MakeState("root", 30), new(ChangeReason: "init"), true))!;
        var n1 = (await history.CommitChangeAsync(n0.Id, MakeState("child", 50), new(ChangeReason: "edit"), true))!;
        history.ReleaseDatabase();

        // Remove index.sqlite and sidecars while keeping JSON files intact.
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var p = Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName + suffix);
            if (File.Exists(p)) File.Delete(p);
        }

        var recovered = new ProjectHistoryService(storage);
        recovered.OpenOrCreate(readOnly: false, preferredCurrentId: n1.Id);
        Assert.IsTrue(File.Exists(Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName)));
        Assert.AreEqual(2, recovered.Database!.GetNodeCount());
        Assert.AreEqual("child", recovered.MaterializeState(n1.Id, useCache: false).Timeline.Clips[0].Name);
        recovered.ReleaseDatabase();
    }

    [TestMethod]
    public async Task ReadOnlyModeAutoRebuildsInMemoryWhenIndexIsCorrupt()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        var storage = new ProjectPersistenceService(projectRoot);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var n0 = (await history.CommitChangeAsync(Guid.Empty, MakeState("ro0", 30), new(ChangeReason: "init"), true))!;
        var n1 = (await history.CommitChangeAsync(n0.Id, MakeState("ro1", 40), new(ChangeReason: "edit"), true))!;
        history.ReleaseDatabase();

        var project = storage.ReadProject();
        project.LastSnapshotID = n1.Id;
        await storage.WriteProjectAsync(project);

        var dbPath = Path.Combine(storage.HistoryRoot, ProjectHistoryIndexDatabase.FileName);
        const string corruptPayload = "CORRUPT_SQLITE_HEADER";
        File.WriteAllText(dbPath, corruptPayload);

        // Read-only readers must succeed without modifying the corrupt file on disk.
        var graph = ProjectHistoryReader.Read(projectRoot);
        Assert.HasCount(3, graph.History.Nodes); // 2 real nodes + virtual Origin (Guid.Empty)
        Assert.IsTrue(graph.History.Nodes.Any(n => n.SnapshotId == Guid.Empty && n.SnapshotReason == HistorySnapshotReasons.Origin));
        Assert.AreEqual(n1.Id, graph.History.State.CurrentSnapshotId);

        var read = ProjectHistoryStore.ReadForRender(projectRoot, project, ProjectPersistenceService.Options, $"snapshot:{n1.Id}");
        Assert.AreEqual("ro1", read.Timeline.Clips[0].Name);

        Assert.AreEqual(corruptPayload, File.ReadAllText(dbPath));
        Assert.AreEqual(0, Directory.GetFiles(storage.HistoryRoot, "index.sqlite.corrupt.*").Length);
    }

    [TestMethod]
    public async Task ProjectPropertiesAndUserDefinedPropertiesAreExcludedFromHistoryAndIgnoredOnRestore()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var project = new ProjectJSONStructure
        {
            ProjectName = "PropsTest",
            ProjectUniqueId = Guid.CreateVersion7(),
            RelativeWidth = 1920,
            RelativeHeight = 1080,
            TargetFrameRate = 30,
            Properties = new() { ["EnableHDR"] = "True", ["CustomInternal"] = "v1" },
            UserDefinedProperties = new() { ["Author"] = "Alice" },
        };

        var captured = ProjectSettingsSnapshot.Capture(project);
        Assert.IsEmpty(captured.Properties);
        Assert.IsEmpty(captured.UserDefinedProperties);

        // Legacy snapshot JSON containing Properties and UserDefinedProperties must ignore them on deserialize and ApplyTo.
        const string legacySettingsJson = """
            {
              "FrameRate": 60,
              "Width": 1280,
              "Height": 720,
              "CoverPath": "assets/covers/old.png",
              "Properties": { "EnableHDR": "False", "LegacyOnly": "stale" },
              "UserDefinedProperties": { "Author": "OldAuthor", "Removed": "yes" }
            }
            """;
        var deserialized = JsonSerializer.Deserialize<ProjectSettingsSnapshot>(legacySettingsJson, ProjectPersistenceService.Options)!;
        Assert.IsEmpty(deserialized.Properties);
        Assert.IsEmpty(deserialized.UserDefinedProperties);

        // Even an in-memory snapshot with populated dictionaries must not overwrite project Properties/UserDefinedProperties.
        deserialized.Properties["EnableHDR"] = "False";
        deserialized.UserDefinedProperties["Author"] = "OldAuthor";
        deserialized.ApplyTo(project);
        Assert.AreEqual(60u, project.TargetFrameRate);
        Assert.AreEqual(1280, project.RelativeWidth);
        Assert.AreEqual(720, project.RelativeHeight);
        Assert.AreEqual("True", project.Properties["EnableHDR"]);
        Assert.AreEqual("v1", project.Properties["CustomInternal"]);
        Assert.AreEqual("Alice", project.UserDefinedProperties["Author"]);

        // History diff ignores Properties and UserDefinedProperties changes.
        var before = MakeState("clip-v1");
        before.Project.Settings.Properties["EnableHDR"] = "False";
        before.Project.Settings.UserDefinedProperties["Author"] = "A";
        var after = MakeState("clip-v1");
        after.Project.Settings.Properties["EnableHDR"] = "True";
        after.Project.Settings.UserDefinedProperties["Author"] = "B";
        var diff = ProjectHistoryPatchCodec.BuildPatch(before, after);
        Assert.IsFalse(diff.HasChanges);

        // Written snapshot JSON on disk must not include Properties or UserDefinedProperties under Settings.
        var node = (await history.CommitChangeAsync(Guid.Empty, after, new(ChangeReason: "init"), true))!;
        var snapJson = File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(storage.HistoryRoot, node.RelativePath));
        using var snapDoc = JsonDocument.Parse(snapJson);
        var settingsElement = snapDoc.RootElement.GetProperty("Project").GetProperty("Settings");
        Assert.IsFalse(settingsElement.TryGetProperty("Properties", out _));
        Assert.IsFalse(settingsElement.TryGetProperty("UserDefinedProperties", out _));
        history.ReleaseDatabase();
    }

    [TestMethod]
    public async Task RpcEditsToProjectPropertiesWriteDirectlyToProjectFileWithoutCreatingSnapshot()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        var opened = await client.OpenProjectAsync(new() { ProjectRoot = projectRoot });
        var initialHistory = await client.GetProjectHistoryAsync();
        Assert.HasCount(1, initialHistory.Nodes);
        Assert.AreEqual(Guid.Empty, initialHistory.Nodes[0].SnapshotId);
        Assert.AreEqual(Guid.Empty, initialHistory.State.CurrentSnapshotId);

        // 1. ExecuteProjectEdit(SetSettings) with only Properties/UserDefinedProperties writes project.pjfc directly and creates no snapshot.
        var setPropsResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetSettings,
            ParametersJson = """{"EnableHDR":true,"HdrMaximumBrightness":1200,"UserDefinedProperties":{"Author":"Bob","Tag":"v1"}}""",
            SessionId = opened.State.Version.SessionId,
            ExpectedRevision = opened.State.Version.Revision,
        });
        Assert.HasCount(1, (await client.GetProjectHistoryAsync()).Nodes);
        var onDisk1 = ProjectPersistenceService.Read<ProjectJSONStructure>(Path.Combine(projectRoot, "project.pjfc"));
        Assert.AreEqual("True", onDisk1.Properties["EnableHDR"]);
        Assert.AreEqual("1200", onDisk1.Properties["HdrMaximumBrightness"]);
        Assert.AreEqual("Bob", onDisk1.UserDefinedProperties["Author"]);
        Assert.AreEqual("v1", onDisk1.UserDefinedProperties["Tag"]);

        // 2. ApplyDraftState modifying only Project.Properties and UserDefinedProperties writes directly without creating a snapshot.
        var projForApply = ProjectPersistenceService.Decode<ProjectJSONStructure>(setPropsResp.State.ProjectJson);
        projForApply.Properties["ReferenceLines"] = "[100,200]";
        projForApply.UserDefinedProperties["Tag"] = "v2";
        var applyRev = await client.ApplyDraftStateAsync(new()
        {
            ProjectJson = ProjectPersistenceService.Encode(projForApply),
            TimelineJson = setPropsResp.State.TimelineJson,
            AssetsJson = setPropsResp.State.AssetsJson,
            NoSave = false,
            AutoSave = false,
        });
        Assert.IsFalse(applyRev.IsDirty);
        Assert.HasCount(1, (await client.GetProjectHistoryAsync()).Nodes);
        var onDisk2 = ProjectPersistenceService.Read<ProjectJSONStructure>(Path.Combine(projectRoot, "project.pjfc"));
        Assert.AreEqual("[100,200]", onDisk2.Properties["ReferenceLines"]);
        Assert.AreEqual("v2", onDisk2.UserDefinedProperties["Tag"]);

        // 3. Create two timeline snapshots, then edit properties via RPC, then Undo -> properties must be preserved.
        var stateNow = await client.GetProjectStateAsync();
        var draft1 = ProjectPersistenceService.Decode<DraftStructureJSON>(stateNow.TimelineJson);
        draft1.Duration = 100;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = stateNow.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft1),
                AssetsJson = stateNow.AssetsJson,
                Change = new() { ChangeReason = "timeline-1" },
            },
            NoSlot = false,
        });
        var countAfterSnap1 = (await client.GetProjectHistoryAsync()).Nodes.Count;
        Assert.AreEqual(2, countAfterSnap1); // Origin + timeline-1

        // SaveProject with NoSlot=false changing ONLY properties must NOT create a new snapshot.
        var stateAfterSnap1 = await client.GetProjectStateAsync();
        var projForSave = ProjectPersistenceService.Decode<ProjectJSONStructure>(stateAfterSnap1.ProjectJson);
        projForSave.Properties["InteractableEditor_ShowReferenceLines"] = "True";
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = ProjectPersistenceService.Encode(projForSave),
                TimelineJson = stateAfterSnap1.TimelineJson,
                AssetsJson = stateAfterSnap1.AssetsJson,
            },
            NoSlot = false,
        });
        Assert.AreEqual(countAfterSnap1, (await client.GetProjectHistoryAsync()).Nodes.Count);
        var onDisk3 = ProjectPersistenceService.Read<ProjectJSONStructure>(Path.Combine(projectRoot, "project.pjfc"));
        Assert.AreEqual("True", onDisk3.Properties["InteractableEditor_ShowReferenceLines"]);

        // Mixed SetSettings (WidthPixels + UserDefinedProperties) creates a history node for resolution and persists both.
        var stateBeforeMixed = await client.GetProjectStateAsync();
        await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetSettings,
            ParametersJson = """{"WidthPixels":1280,"HeightPixels":720,"UserDefinedProperties":{"Tag":"v3"}}""",
            SessionId = stateBeforeMixed.Version.SessionId,
            ExpectedRevision = stateBeforeMixed.Version.Revision,
        });
        Assert.AreEqual(countAfterSnap1 + 1, (await client.GetProjectHistoryAsync()).Nodes.Count);

        // Undo restores resolution to 1920x1080, but preserves Properties and UserDefinedProperties ("Tag" == "v3").
        var undone = await client.UndoAsync();
        Assert.IsTrue(undone.Changed);
        var afterUndo = await client.GetProjectStateAsync();
        var restoredProject = ProjectPersistenceService.Decode<ProjectJSONStructure>(afterUndo.ProjectJson);
        Assert.AreEqual(1920, restoredProject.RelativeWidth);
        Assert.AreEqual(1080, restoredProject.RelativeHeight);
        Assert.AreEqual("True", restoredProject.Properties["EnableHDR"]);
        Assert.AreEqual("[100,200]", restoredProject.Properties["ReferenceLines"]);
        Assert.AreEqual("True", restoredProject.Properties["InteractableEditor_ShowReferenceLines"]);
        Assert.AreEqual("Bob", restoredProject.UserDefinedProperties["Author"]);
        Assert.AreEqual("v3", restoredProject.UserDefinedProperties["Tag"]);
    }

    [TestMethod]
    public async Task VirtualOriginSnapshotSupportsEmptyProjectUndoRedoRestoreAndBranching()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        var userData = Path.Combine(dir.Path, "userdata");
        Directory.CreateDirectory(userData);
        await using var host = new EditingServerHost(projectRoot, userData);
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot });

        // Brand-new project starts at virtual Origin (Guid.Empty).
        var initialGraph = await client.GetHistoryGraphAsync();
        Assert.AreEqual(Guid.Empty, initialGraph.History.State.CurrentSnapshotId);
        Assert.IsFalse(initialGraph.History.State.CanUndo);
        Assert.IsFalse(initialGraph.History.State.CanRedo);
        Assert.HasCount(1, initialGraph.History.Nodes);
        Assert.AreEqual(Guid.Empty, initialGraph.History.Nodes[0].SnapshotId);
        Assert.IsTrue(initialGraph.History.Nodes[0].IsCurrentSnapshot);
        Assert.AreEqual(HistorySnapshotReasons.Origin, initialGraph.History.Nodes[0].SnapshotReason);

        // ReadForRender supports snapshot:00000000-0000-0000-0000-000000000000 directly.
        var projectInfo = ProjectPersistenceService.Read<ProjectJSONStructure>(Path.Combine(projectRoot, "project.pjfc"));
        var (renderOriginTimeline, renderOriginAssets) = ProjectHistoryStore.ReadForRender(
            projectRoot, projectInfo, ProjectPersistenceService.Options, $"snapshot:{Guid.Empty:D}");
        Assert.AreEqual(Guid.Empty, renderOriginTimeline.SnapshotID);
        Assert.IsEmpty(renderOriginTimeline.Clips);
        Assert.IsEmpty(renderOriginTimeline.SoundTracks);
        Assert.IsEmpty(renderOriginAssets);
        Assert.AreEqual(1920, renderOriginTimeline.ProjectSettings?.Width);
        Assert.AreEqual(1080, renderOriginTimeline.ProjectSettings?.Height);
        Assert.AreEqual(30u, renderOriginTimeline.ProjectSettings?.FrameRate);

        // Commit first real snapshot with a clip and an asset.
        var state0 = await client.GetProjectStateAsync();
        var draft1 = ProjectPersistenceService.Decode<DraftStructureJSON>(state0.TimelineJson);
        draft1.Clips = [new ClipDraftDTO { Id = Guid.CreateVersion7(), Name = "FirstClip", Duration = 60 }];
        draft1.Duration = 60;
        var assets1 = new List<AssetItem> { new() { AssetId = "a-1", Name = "clip.mp4", Path = "asset/clip.mp4" } };
        var rev1 = await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = state0.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft1),
                AssetsJson = ProjectPersistenceService.Encode(assets1),
                Change = new() { ChangeReason = "add-first-clip" },
            },
            NoSlot = false,
        });
        var snap1 = rev1.SnapshotId;
        Assert.AreNotEqual(Guid.Empty, snap1);

        var graphAfter1 = await client.GetHistoryGraphAsync();
        Assert.AreEqual(snap1, graphAfter1.History.State.CurrentSnapshotId);
        Assert.IsTrue(graphAfter1.History.State.CanUndo);
        Assert.IsFalse(graphAfter1.History.State.CanRedo);
        Assert.HasCount(2, graphAfter1.History.Nodes);
        Assert.IsTrue(graphAfter1.Edges.Any(e => e.From == Guid.Empty && e.To == snap1 && e.IsCurrentPath));

        // Undo from first real snapshot returns to virtual Origin (empty timeline + empty assets, preserving project settings).
        var undoRev = await client.UndoAsync();
        Assert.IsTrue(undoRev.Changed);
        Assert.AreEqual(Guid.Empty, undoRev.SnapshotId);
        var stateAtOrigin = await client.GetProjectStateAsync();
        var originDraft = ProjectPersistenceService.Decode<DraftStructureJSON>(stateAtOrigin.TimelineJson);
        var originAssets = ProjectPersistenceService.Decode<List<AssetItem>>(stateAtOrigin.AssetsJson);
        var originProj = ProjectPersistenceService.Decode<ProjectJSONStructure>(stateAtOrigin.ProjectJson);
        Assert.IsEmpty(originDraft.Clips);
        Assert.IsEmpty(originDraft.SoundTracks);
        Assert.AreEqual(0u, originDraft.Duration);
        Assert.IsEmpty(originAssets);
        Assert.AreEqual(1920, originProj.RelativeWidth);
        Assert.AreEqual(1080, originProj.RelativeHeight);
        Assert.AreEqual(30u, originProj.TargetFrameRate);

        var graphAtOrigin = await client.GetHistoryGraphAsync();
        Assert.AreEqual(Guid.Empty, graphAtOrigin.History.State.CurrentSnapshotId);
        Assert.IsFalse(graphAtOrigin.History.State.CanUndo);
        Assert.IsTrue(graphAtOrigin.History.State.CanRedo);

        // Redo from Origin restores snap1.
        var redoRev = await client.RedoAsync();
        Assert.IsTrue(redoRev.Changed);
        Assert.AreEqual(snap1, redoRev.SnapshotId);
        var stateAfterRedo = await client.GetProjectStateAsync();
        var redoDraft = ProjectPersistenceService.Decode<DraftStructureJSON>(stateAfterRedo.TimelineJson);
        Assert.HasCount(1, redoDraft.Clips);
        Assert.AreEqual("FirstClip", redoDraft.Clips[0].Name);

        // RestoreSnapshotAsync(Guid.Empty) directly restores Origin.
        var restoreOriginRev = await client.RestoreSnapshotAsync(Guid.Empty);
        Assert.IsTrue(restoreOriginRev.Changed);
        Assert.AreEqual(Guid.Empty, restoreOriginRev.SnapshotId);

        // Branching from Origin creates a second root child under Origin.
        var stateBeforeBranch = await client.GetProjectStateAsync();
        var draftBranch = ProjectPersistenceService.Decode<DraftStructureJSON>(stateBeforeBranch.TimelineJson);
        draftBranch.Clips = [new ClipDraftDTO { Id = Guid.CreateVersion7(), Name = "BranchClip", Duration = 90 }];
        draftBranch.Duration = 90;
        var revBranch = await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = stateBeforeBranch.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draftBranch),
                AssetsJson = "[]",
                Change = new() { ChangeReason = "branch-from-origin" },
            },
            NoSlot = false,
        });
        var graphBranched = await client.GetHistoryGraphAsync();
        var originNode = graphBranched.History.Nodes.Single(n => n.SnapshotId == Guid.Empty);
        CollectionAssert.Contains(originNode.NextSnapshotIds, snap1);
        CollectionAssert.Contains(originNode.NextSnapshotIds, revBranch.SnapshotId);
    }

    [TestMethod]
    public async Task OrphanSnapshotAndPatchWithMissingParentFallbackToVirtualOrigin()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var missingParentId = Guid.CreateVersion7();

        // 1. Commit a snapshot whose ParentId points to a non-existent snapshot.
        var orphanSnap = (await history.CommitChangeAsync(missingParentId, MakeState("orphan-snap", 45),
            new(ChangeReason: "orphan-snap"), true))!;
        Assert.AreEqual(missingParentId, orphanSnap.ParentId);

        // Previous falls back to Origin (Guid.Empty), and GetGraph attaches orphanSnap under Origin.
        Assert.AreEqual(Guid.Empty, history.Previous(orphanSnap.Id));
        var graph = history.GetGraph(orphanSnap.Id);
        var orphanGraphNode = graph.History.Nodes.Single(n => n.SnapshotId == orphanSnap.Id);
        Assert.AreEqual(Guid.Empty, orphanGraphNode.PreviousSnapshotId);
        Assert.IsTrue(graph.History.State.CanUndo);
        Assert.IsTrue(graph.Edges.Any(e => e.From == Guid.Empty && e.To == orphanSnap.Id && e.IsCurrentPath));

        // 2. Insert a patch node whose ParentId and BaseSnapshotId point to a non-existent snapshot.
        var orphanPatchId = Guid.CreateVersion7();
        var nowUtc = DateTime.UtcNow;
        var nowLocal = nowUtc.ToLocalTime();
        var patchDoc = new HistoryPatchDocument
        {
            Id = orphanPatchId,
            ParentId = missingParentId,
            BaseSnapshotId = missingParentId,
            SavedAtUtc = nowUtc,
            SavedAtLocal = nowLocal,
            ChangeReason = "orphan-patch",
            RpcDomain = HistoryDomains.Asset,
            RpcOperation = "ManageAssets.Import",
            Forward =
            [
                new HistoryPatchOp { Op = HistoryPatchOpKinds.UpsertAsset, Asset = new AssetItem { AssetId = "orphan-asset", Name = "FromOriginPatch", Path = "asset/a.mp4" } },
                new HistoryPatchOp { Op = HistoryPatchOpKinds.SetDurations, Duration = 50, AudioDuration = 0 }
            ],
            BeforeValues =
            [
                new HistoryPatchOp { Op = HistoryPatchOpKinds.SetDurations, Duration = 0, AudioDuration = 0 },
                new HistoryPatchOp { Op = HistoryPatchOpKinds.RemoveAsset, AssetId = "orphan-asset" }
            ],
            AssetCount = 1,
            Duration = 50
        };
        var relPath = ProjectHistoryPatchCodec.BuildRelativePath(nowLocal, HistoryNodeKinds.Patch, orphanPatchId);
        var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(storage.HistoryRoot, relPath);
        var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, patchDoc, ProjectPersistenceService.Options);
        history.Database!.InsertNodeAndAdvanceMeta(new HistoryIndexNode
        {
            Id = orphanPatchId,
            ParentId = missingParentId,
            Kind = HistoryNodeKinds.Patch,
            BaseSnapshotId = missingParentId,
            RelativePath = relPath,
            SavedAtUtc = nowUtc,
            SavedAtLocal = nowLocal,
            ChangeReason = "orphan-patch",
            AssetCount = 1,
            Duration = 50,
            FileSizeBytes = size,
            Sha256 = sha
        }, null, isDirty: true, resetSnapshotCounters: false);

        // Materializing the orphan patch falls back to Origin empty state as base instead of throwing.
        var materialized = history.MaterializeState(orphanPatchId, useCache: false);
        Assert.HasCount(1, materialized.Assets);
        Assert.AreEqual("FromOriginPatch", materialized.Assets[0].Name);
        Assert.AreEqual(50u, materialized.Timeline.Duration);
        Assert.AreEqual(Guid.Empty, history.Previous(orphanPatchId));

        history.ReleaseDatabase();
    }

    [TestMethod]
    public async Task EditingRpcPatchDumpsCommandAndBeforeValuesWithoutUpsertClip()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        // Seed initial snapshot with one clip.
        var clipId = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "OriginalName",
                StartFrame = 10,
                Duration = 60,
                LayerIndex = 0,
                SubLayerIndex = 0,
                TargetWidth = 1920,
                TargetHeight = 1080
            }
        ];
        draft0.Duration = 70;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        // 1. MoveClip via Editing RPC
        var beforeMove = await client.GetProjectStateAsync();
        var moveResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.MoveClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, StartFrame = 120u, TrackId = 2u }),
            Tracks = [0, 1, 2],
            SessionId = beforeMove.Version.SessionId,
            ExpectedRevision = beforeMove.Version.Revision
        });

        // 2. RenameClip via Editing RPC
        var renameResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.RenameClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, Name = "RenamedClip" }),
            Tracks = [0, 1, 2],
            SessionId = moveResp.State.Version.SessionId,
            ExpectedRevision = moveResp.State.Version.Revision
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);

        var moveNode = db.GetNode(moveResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, moveNode.Kind);
        var moveJson = File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, moveNode.RelativePath));
        StringAssert.DoesNotMatch(moveJson, new System.Text.RegularExpressions.Regex("upsert_clip"));
        using (var moveRaw = JsonDocument.Parse(moveJson))
            Assert.IsFalse(moveRaw.RootElement.TryGetProperty("Command", out _));
        var moveDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(moveJson, ProjectPersistenceService.Options)!;
        Assert.AreEqual(HistoryDomains.Timeline, moveDoc.RpcDomain);
        Assert.AreEqual("ExecuteProjectEdit.MoveClip", moveDoc.RpcOperation);
        var moveForwardOp = moveDoc.Forward.Single(op => op.Op == HistoryPatchOpKinds.ClipTiming);
        Assert.AreEqual(clipId, moveForwardOp.ClipId);
        Assert.AreEqual(120u, moveForwardOp.StartFrame);
        Assert.AreEqual(2u, moveForwardOp.TrackId);
        Assert.IsNotNull(moveDoc.BeforeValues);
        var moveBeforeOp = moveDoc.BeforeValues.Single(op => op.Op == HistoryPatchOpKinds.ClipTiming);
        Assert.AreEqual(10u, moveBeforeOp.StartFrame);
        Assert.AreEqual(0u, moveBeforeOp.TrackId);

        var renameNode = db.GetNode(renameResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, renameNode.Kind);
        var renameDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, renameNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.RenameClip", renameDoc.RpcOperation);
        Assert.AreEqual("RenamedClip", renameDoc.Forward.Single(op => op.Op == HistoryPatchOpKinds.RenameClip).Name);
        Assert.AreEqual("OriginalName", renameDoc.BeforeValues?.Single(op => op.Op == HistoryPatchOpKinds.RenameClip).Name);

        // Undo RenameClip -> L2 rollback via BeforeValues
        await client.UndoAsync();
        var afterUndo1 = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson);
        Assert.AreEqual("OriginalName", afterUndo1.Clips[0].Name);
        Assert.AreEqual(120u, afterUndo1.Clips[0].StartFrame);
        Assert.AreEqual(2u, afterUndo1.Clips[0].LayerIndex);

        // Undo MoveClip -> L2 rollback via BeforeValues
        await client.UndoAsync();
        var afterUndo2 = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson);
        Assert.AreEqual("OriginalName", afterUndo2.Clips[0].Name);
        Assert.AreEqual(10u, afterUndo2.Clips[0].StartFrame);
        Assert.AreEqual(0u, afterUndo2.Clips[0].LayerIndex);

        // Redo both -> forward replay
        await client.RedoAsync();
        await client.RedoAsync();
        var afterRedo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson);
        Assert.AreEqual("RenamedClip", afterRedo.Clips[0].Name);
        Assert.AreEqual(120u, afterRedo.Clips[0].StartFrame);
        Assert.AreEqual(2u, afterRedo.Clips[0].LayerIndex);
    }

    [TestMethod]
    public async Task RemoveClipPatchOmitsBeforeValuesAndUndoFallsBackToBaseSnapshot()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        var clip1Id = Guid.CreateVersion7();
        var clip2Id = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO { Id = clip1Id, Name = "Clip1", StartFrame = 0, Duration = 50, LayerIndex = 0 },
            new ClipDraftDTO { Id = clip2Id, Name = "Clip2", StartFrame = 50, Duration = 40, LayerIndex = 0 }
        ];
        draft0.Duration = 90;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        // Move clip 1, then remove clip 2
        var st1 = await client.GetProjectStateAsync();
        var moveResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.MoveClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clip1Id, StartFrame = 25u }),
            Tracks = [0],
            SessionId = st1.Version.SessionId,
            ExpectedRevision = st1.Version.Revision
        });
        var removeResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.RemoveClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clip2Id }),
            Tracks = [0],
            SessionId = moveResp.State.Version.SessionId,
            ExpectedRevision = moveResp.State.Version.Revision
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
        var removeNode = db.GetNode(removeResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, removeNode.Kind);
        var removeJson = File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, removeNode.RelativePath));
        StringAssert.DoesNotMatch(removeJson, new System.Text.RegularExpressions.Regex("upsert_clip"));
        var removeDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(removeJson, ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.RemoveClip", removeDoc.RpcOperation);
        Assert.IsNotNull(removeDoc.BeforeValues);
        Assert.IsTrue(removeDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.RemoveClip && op.ClipId == clip2Id));
        Assert.IsTrue(removeDoc.BeforeValues.Any(op => op.Op == HistoryPatchOpKinds.AddClip && op.ClipId == clip2Id && op.Clip?.Name == "Clip2"));

        // Undo RemoveClip with cache disabled -> restores Clip2 + moved Clip1 via L2 BeforeValues (add_clip)
        await client.UndoAsync();
        var afterUndo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson);
        Assert.HasCount(2, afterUndo.Clips);
        Assert.AreEqual(25u, afterUndo.Clips.Single(c => c.Id == clip1Id).StartFrame);
        Assert.AreEqual("Clip2", afterUndo.Clips.Single(c => c.Id == clip2Id).Name);

        // Redo RemoveClip -> removes Clip2 again
        await client.RedoAsync();
        var afterRedo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson);
        Assert.HasCount(1, afterRedo.Clips);
        Assert.AreEqual(clip1Id, afterRedo.Clips[0].Id);
    }

    [TestMethod]
    public async Task AddingNewClipProducesReversibleAddClipPatchAndUpsertClipOpIsRejected()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate();

        var s0 = MakeState("clip0");
        var n0 = (await history.CommitChangeAsync(Guid.Empty, s0, new(ChangeReason: "init"), true))!;
        Assert.AreEqual(HistoryNodeKinds.Snapshot, n0.Kind);

        // Adding a new clip produces a reversible add_clip patch (with remove_clip rollback).
        var s1 = MakeState("clip0");
        var newClipId = Guid.CreateVersion7();
        s1.Timeline.Clips = [.. s1.Timeline.Clips, new ClipDraftDTO { Id = newClipId, Name = "AddedClip", Duration = 42 }];
        var n1 = (await history.CommitChangeAsync(n0.Id, s1, new(ChangeReason: "add-clip", RpcDomain: HistoryDomains.Timeline, RpcOperation: "ApplyDraftState"), true))!;
        Assert.AreEqual(HistoryNodeKinds.Patch, n1.Kind);
        var patchDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(storage.HistoryRoot, n1.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.IsTrue(patchDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.AddClip && op.ClipId == newClipId && op.Clip?.Name == "AddedClip"));
        Assert.IsNotNull(patchDoc.BeforeValues);
        Assert.IsTrue(patchDoc.BeforeValues.Any(op => op.Op == HistoryPatchOpKinds.RemoveClip && op.ClipId == newClipId));

        var materialized = history.MaterializeState(n1.Id, useCache: false);
        Assert.IsTrue(materialized.Timeline.Clips.Any(c => c.Id == newClipId && c.Name == "AddedClip"));

        var rolledBack = history.MaterializeState(n0.Id, currentId: n1.Id, currentState: materialized, useCache: false);
        Assert.IsFalse(rolledBack.Timeline.Clips.Any(c => c.Id == newClipId));

        // Applying an unsupported "upsert_clip" op or duplicating an existing clip via add_clip must fail.
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ProjectHistoryPatchCodec.ApplyOps(s0.DeepClone(), [new HistoryPatchOp { Op = "upsert_clip" }]));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ProjectHistoryPatchCodec.ApplyOps(s0.DeepClone(), [new HistoryPatchOp { Op = HistoryPatchOpKinds.AddClip, ClipId = s0.Timeline.Clips[0].Id, Clip = s0.Timeline.Clips[0] }]));

        history.ReleaseDatabase();
    }

    [TestMethod]
    public async Task SetupClipTimingUpdatesAllTimingFieldsInSingleClipTimingPatch()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        var clipId = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "TimingClip",
                StartFrame = 10,
                RelativeStartFrame = 5,
                Duration = 60,
                LayerIndex = 0,
                SubLayerIndex = 0
            }
        ];
        draft0.Duration = 70;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        var beforeTiming = await client.GetProjectStateAsync();
        var timingResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetupClipTiming,
            ParametersJson = JsonSerializer.Serialize(new
            {
                ClipId = clipId,
                StartFrame = 100u,
                RelativeStartFrame = 20u,
                DurationFrames = 90u,
                TrackId = 2u,
                SubLayerIndex = 1u
            }),
            Tracks = [0, 1, 2],
            SessionId = beforeTiming.Version.SessionId,
            ExpectedRevision = beforeTiming.Version.Revision
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
        var timingNode = db.GetNode(timingResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, timingNode.Kind);
        var timingDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, timingNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.SetupClipTiming", timingDoc.RpcOperation);
        var fwd = timingDoc.Forward.Single(op => op.Op == HistoryPatchOpKinds.ClipTiming);
        Assert.AreEqual(100u, fwd.StartFrame);
        Assert.AreEqual(20u, fwd.SourceStartFrame);
        Assert.AreEqual(90u, fwd.DurationFrames);
        Assert.AreEqual(2u, fwd.TrackId);
        Assert.AreEqual(1u, fwd.SubLayerIndex);
        Assert.IsNotNull(timingDoc.BeforeValues);
        var bwd = timingDoc.BeforeValues.Single(op => op.Op == HistoryPatchOpKinds.ClipTiming);
        Assert.AreEqual(10u, bwd.StartFrame);
        Assert.AreEqual(5u, bwd.SourceStartFrame);
        Assert.AreEqual(60u, bwd.DurationFrames);
        Assert.AreEqual(0u, bwd.TrackId);
        Assert.AreEqual(0u, bwd.SubLayerIndex);

        // Undo restores all five fields via clip_timing BeforeValues
        await client.UndoAsync();
        var afterUndo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual(10u, afterUndo.StartFrame);
        Assert.AreEqual(5u, afterUndo.RelativeStartFrame);
        Assert.AreEqual(60u, afterUndo.Duration);
        Assert.AreEqual(0u, afterUndo.LayerIndex);
        Assert.AreEqual(0u, afterUndo.SubLayerIndex);

        // Redo reapplies all five fields via clip_timing Forward
        await client.RedoAsync();
        var afterRedo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual(100u, afterRedo.StartFrame);
        Assert.AreEqual(20u, afterRedo.RelativeStartFrame);
        Assert.AreEqual(90u, afterRedo.Duration);
        Assert.AreEqual(2u, afterRedo.LayerIndex);
        Assert.AreEqual(1u, afterRedo.SubLayerIndex);
    }

    [TestMethod]
    public async Task ReadNodeDetailReturnsPatchOperationsSnapshotReasonAndFilePath()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        // 1. Virtual origin node
        var originDetail = ProjectHistoryReader.ReadNodeDetail(projectRoot, Guid.Empty);
        Assert.IsNotNull(originDetail);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, originDetail.NodeKind);
        Assert.AreEqual(HistorySnapshotReasons.Origin, originDetail.SnapshotReason);
        Assert.IsFalse(originDetail.FileExists);

        // 2. Initial snapshot node
        var clipId = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "ClipA",
                StartFrame = 10,
                Duration = 60,
                LayerIndex = 0
            }
        ];
        draft0.Duration = 70;
        var seedRev = await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "Initial seed", Detail = "Added ClipA for testing" }
            },
            NoSlot = false
        });

        var snapDetail = ProjectHistoryReader.ReadNodeDetail(projectRoot, seedRev.SnapshotId);
        Assert.IsNotNull(snapDetail);
        Assert.AreEqual(HistoryNodeKinds.Snapshot, snapDetail.NodeKind);
        Assert.AreEqual(HistorySnapshotReasons.Initial, snapDetail.SnapshotReason);
        Assert.AreEqual("Initial seed", snapDetail.ChangeReason);
        Assert.AreEqual("Added ClipA for testing", snapDetail.DetailedChangeReason);
        Assert.IsTrue(snapDetail.FileExists);
        Assert.IsTrue(File.Exists(snapDetail.FilePath));
        StringAssert.Contains(snapDetail.FilePath, $"snapshot_{seedRev.SnapshotId:D}.json");

        // 3. Patch node
        var beforeRename = await client.GetProjectStateAsync();
        var renameResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.RenameClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, Name = "ClipB" }),
            Tracks = [0],
            SessionId = beforeRename.Version.SessionId,
            ExpectedRevision = beforeRename.Version.Revision
        });

        var patchDetail = ProjectHistoryReader.ReadNodeDetail(projectRoot, renameResp.State.Version.SnapshotId);
        Assert.IsNotNull(patchDetail);
        Assert.AreEqual(HistoryNodeKinds.Patch, patchDetail.NodeKind);
        Assert.AreEqual(seedRev.SnapshotId, patchDetail.BaseSnapshotId);
        Assert.AreEqual("ExecuteProjectEdit.RenameClip", patchDetail.RpcOperation);
        Assert.IsTrue(patchDetail.FileExists);
        Assert.IsTrue(File.Exists(patchDetail.FilePath));
        StringAssert.Contains(patchDetail.FilePath, $"patch_{renameResp.State.Version.SnapshotId:D}.json");
        Assert.IsTrue(patchDetail.HasBeforeValues);
        Assert.IsTrue(patchDetail.PatchOperations.Any(op =>
            op.Op == HistoryPatchOpKinds.RenameClip && op.Summary.Contains("ClipB", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SetupClipGeometryUpdatesAllGeometryFieldsInSinglePatchAndKeepsLegacyOpsCompatible()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        var clipId = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "GeoClip",
                Duration = 60,
                StartingX = 1,
                StartingY = 2,
                TargetX = 10,
                TargetY = 20,
                TargetWidth = 640,
                TargetHeight = 360,
                Rotation = 15f,
                Opacity = 0.8f
            }
        ];
        draft0.Duration = 60;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        var beforeGeo = await client.GetProjectStateAsync();
        var geoResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetupClipGeometry,
            ParametersJson = JsonSerializer.Serialize(new
            {
                ClipId = clipId,
                StartingX = 12,
                StartingY = 24,
                XPixels = 100,
                YPixels = 200,
                WidthPixels = 1280,
                HeightPixels = 720,
                RotationDegrees = 45f,
                Opacity = 0.5f
            }),
            Tracks = [0],
            SessionId = beforeGeo.Version.SessionId,
            ExpectedRevision = beforeGeo.Version.Revision
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
        var geoNode = db.GetNode(geoResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, geoNode.Kind);
        var geoDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, geoNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.SetupClipGeometry", geoDoc.RpcOperation);
        var fwd = geoDoc.Forward.Single(op => op.Op == HistoryPatchOpKinds.ClipGeometry);
        Assert.AreEqual(12, fwd.StartingX);
        Assert.AreEqual(24, fwd.StartingY);
        Assert.AreEqual(100, fwd.XPixels);
        Assert.AreEqual(200, fwd.YPixels);
        Assert.AreEqual(1280, fwd.WidthPixels);
        Assert.AreEqual(720, fwd.HeightPixels);
        Assert.AreEqual(45f, fwd.Rotation);
        Assert.AreEqual(0.5f, fwd.Opacity);
        Assert.IsNotNull(geoDoc.BeforeValues);
        var bwd = geoDoc.BeforeValues.Single(op => op.Op == HistoryPatchOpKinds.ClipGeometry);
        Assert.AreEqual(1, bwd.StartingX);
        Assert.AreEqual(2, bwd.StartingY);
        Assert.AreEqual(10, bwd.XPixels);
        Assert.AreEqual(20, bwd.YPixels);
        Assert.AreEqual(640, bwd.WidthPixels);
        Assert.AreEqual(360, bwd.HeightPixels);
        Assert.AreEqual(15f, bwd.Rotation);
        Assert.AreEqual(0.8f, bwd.Opacity);

        // Undo & Redo round-trip
        await client.UndoAsync();
        var afterUndo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual(1, afterUndo.StartingX);
        Assert.AreEqual(2, afterUndo.StartingY);
        Assert.AreEqual(10, afterUndo.TargetX);
        Assert.AreEqual(20, afterUndo.TargetY);
        Assert.AreEqual(640, afterUndo.TargetWidth);
        Assert.AreEqual(360, afterUndo.TargetHeight);
        Assert.AreEqual(15f, afterUndo.Rotation);
        Assert.AreEqual(0.8f, afterUndo.Opacity);

        await client.RedoAsync();
        var afterRedo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual(12, afterRedo.StartingX);
        Assert.AreEqual(24, afterRedo.StartingY);
        Assert.AreEqual(100, afterRedo.TargetX);
        Assert.AreEqual(200, afterRedo.TargetY);
        Assert.AreEqual(1280, afterRedo.TargetWidth);
        Assert.AreEqual(720, afterRedo.TargetHeight);
        Assert.AreEqual(45f, afterRedo.Rotation);
        Assert.AreEqual(0.5f, afterRedo.Opacity);

        // Strict validation: WidthPixels / HeightPixels must be > 0
        Assert.ThrowsExactly<ArgumentException>(() =>
            TimelineEditing.SetupGeometry(afterRedo, JsonSerializer.SerializeToElement(new { WidthPixels = 0 })));
        Assert.ThrowsExactly<ArgumentException>(() =>
            TimelineEditing.SetupGeometry(afterRedo, JsonSerializer.SerializeToElement(new { TargetHeight = -10 })));

        // Legacy RPC (SetClipPosition) still works and emits clip_geometry
        var beforeLegacyRpc = await client.GetProjectStateAsync();
        var legacyResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetClipPosition,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, XPixels = 321, YPixels = 654 }),
            Tracks = [0],
            SessionId = beforeLegacyRpc.Version.SessionId,
            ExpectedRevision = beforeLegacyRpc.Version.Revision
        });
        var legacyNode = db.GetNode(legacyResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, legacyNode.Kind);
        var legacyClip = ProjectPersistenceService.Decode<DraftStructureJSON>(legacyResp.State.TimelineJson).Clips[0];
        Assert.AreEqual(321, legacyClip.TargetX);
        Assert.AreEqual(654, legacyClip.TargetY);

        // Legacy patch ops replay cleanly via ApplyOps
        var replayState = MakeState("geo");
        var replayClipId = replayState.Timeline.Clips[0].Id;
        ProjectHistoryPatchCodec.ApplyOps(replayState,
        [
            new HistoryPatchOp { Op = HistoryPatchOpKinds.SetClipPosition, ClipId = replayClipId, XPixels = 55, YPixels = 66 },
            new HistoryPatchOp { Op = HistoryPatchOpKinds.SetClipSize, ClipId = replayClipId, WidthPixels = 800, HeightPixels = 600 },
            new HistoryPatchOp { Op = HistoryPatchOpKinds.SetClipRotation, ClipId = replayClipId, Rotation = 90f },
            new HistoryPatchOp { Op = HistoryPatchOpKinds.SetClipOpacity, ClipId = replayClipId, Opacity = 0.25f }
        ]);
        var replayed = replayState.Timeline.Clips[0];
        Assert.AreEqual(55, replayed.TargetX);
        Assert.AreEqual(66, replayed.TargetY);
        Assert.AreEqual(800, replayed.TargetWidth);
        Assert.AreEqual(600, replayed.TargetHeight);
        Assert.AreEqual(90f, replayed.Rotation);
        Assert.AreEqual(0.25f, replayed.Opacity);
    }

    [TestMethod]
    public async Task SetClipMetadataAndBindedSoundTrackProduceReversiblePatches()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        var clipId = Guid.CreateVersion7();
        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "MetaClip",
                Duration = 60,
                BindedSoundTrack = "",
                MetaData = new Dictionary<string, object> { ["Text"] = "Hello", ["FontSize"] = 24 }
            }
        ];
        draft0.Duration = 60;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);

        // 1. BindedSoundTrack RPC -> set_clip_binded_soundtrack patch
        var s1 = await client.GetProjectStateAsync();
        var bindResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetClipBindedSoundTrack,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, BindedSoundTrack = "st-audio-1" }),
            Tracks = [0],
            SessionId = s1.Version.SessionId,
            ExpectedRevision = s1.Version.Revision
        });
        var bindNode = db.GetNode(bindResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, bindNode.Kind);
        var bindDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, bindNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.SetClipBindedSoundTrack", bindDoc.RpcOperation);
        Assert.IsTrue(bindDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.SetClipBindedSoundTrack && op.BindedSoundTrack == "st-audio-1"));
        Assert.IsNotNull(bindDoc.BeforeValues);

        // 2. MetaData RPC (add, modify, remove) -> set_clip_metadata patch
        var s2 = await client.GetProjectStateAsync();
        var metaResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SetClipMetadata,
            ParametersJson = JsonSerializer.Serialize(new
            {
                ClipId = clipId,
                Entries = new Dictionary<string, object>
                {
                    ["Text"] = "World",
                    ["Style"] = new { Bold = true, Color = "#FFFFFF" }
                },
                RemoveKeys = new[] { "FontSize" }
            }),
            Tracks = [0],
            SessionId = s2.Version.SessionId,
            ExpectedRevision = s2.Version.Revision
        });
        var metaNode = db.GetNode(metaResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, metaNode.Kind);
        var metaDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, metaNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.SetClipMetadata", metaDoc.RpcOperation);
        Assert.IsTrue(metaDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.SetClipMetadata && op.FieldId == "Text"));
        Assert.IsTrue(metaDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.SetClipMetadata && op.FieldId == "Style"));
        Assert.IsTrue(metaDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.SetClipMetadata && op.FieldId == "FontSize" && op.Removed == true));
        Assert.IsNotNull(metaDoc.BeforeValues);

        // Undo MetaData -> restores Hello + FontSize=24 and removes Style
        await client.UndoAsync();
        var afterUndoMeta = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual("st-audio-1", afterUndoMeta.BindedSoundTrack);
        Assert.AreEqual("Hello", ((JsonElement)afterUndoMeta.MetaData!["Text"]).GetString());
        Assert.AreEqual(24, ((JsonElement)afterUndoMeta.MetaData["FontSize"]).GetInt32());
        Assert.IsFalse(afterUndoMeta.MetaData.ContainsKey("Style"));

        // Undo BindedSoundTrack -> restores ""
        await client.UndoAsync();
        var afterUndoBind = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual("", afterUndoBind.BindedSoundTrack);

        // Redo both
        await client.RedoAsync();
        await client.RedoAsync();
        var afterRedo = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson).Clips[0];
        Assert.AreEqual("st-audio-1", afterRedo.BindedSoundTrack);
        Assert.AreEqual("World", ((JsonElement)afterRedo.MetaData!["Text"]).GetString());
        Assert.IsFalse(afterRedo.MetaData.ContainsKey("FontSize"));
        Assert.IsTrue(((JsonElement)afterRedo.MetaData["Style"]).GetProperty("Bold").GetBoolean());
    }

    [TestMethod]
    public async Task EffectProvidersReorderAndCombinedMutationsProduceReversiblePatches()
    {
        using var dir = new TempDir();
        var projectRoot = CreateMinimalProject(dir.Path);
        await using var host = new EditingServerHost(projectRoot, Path.Combine(dir.Path, "userdata"));
        await using var client = host.ConnectGui("tester");

        await client.OpenProjectAsync(new() { ProjectRoot = projectRoot, HistoryMemoryCacheCapacity = 0 });

        var clipId = Guid.CreateVersion7();
        var p1 = Guid.CreateVersion7();
        var p2 = Guid.CreateVersion7();
        var p3 = Guid.CreateVersion7();
        var p4 = Guid.CreateVersion7();
        var p5 = Guid.CreateVersion7();

        EffectProviderJSONStructure MakeProvider(Guid id, string name, bool enabled = true, Dictionary<string, object>? fields = null) => new()
        {
            Id = id,
            TypeName = "TestEffect",
            FromPlugin = "TestPlugin",
            Name = name,
            Enabled = enabled,
            AnchorsBindingState = new(),
            StaticFields = fields
        };

        var initialState = await client.GetProjectStateAsync();
        var draft0 = ProjectPersistenceService.Decode<DraftStructureJSON>(initialState.TimelineJson);
        draft0.Clips =
        [
            new ClipDraftDTO
            {
                Id = clipId,
                Name = "FxClip",
                Duration = 60,
                EffectProviders =
                [
                    MakeProvider(p1, "P1", fields: new() { ["Strength"] = 1.0 }),
                    MakeProvider(p2, "P2"),
                    MakeProvider(p3, "P3"),
                    MakeProvider(p4, "P4")
                ]
            }
        ];
        draft0.Duration = 60;
        await client.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = initialState.ProjectJson,
                TimelineJson = ProjectPersistenceService.Encode(draft0),
                AssetsJson = initialState.AssetsJson,
                Change = new() { ChangeReason = "seed" }
            },
            NoSlot = false
        });

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);

        // 1. Reorder RPC -> reorder_clip_effect_providers patch
        var s1 = await client.GetProjectStateAsync();
        var reorderResp = await client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.ReorderClipEffectProviders,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = clipId, ProviderOrder = new[] { p4, p2, p1, p3 } }),
            Tracks = [0],
            SessionId = s1.Version.SessionId,
            ExpectedRevision = s1.Version.Revision
        });
        var reorderNode = db.GetNode(reorderResp.State.Version.SnapshotId)!;
        Assert.AreEqual(HistoryNodeKinds.Patch, reorderNode.Kind);
        var reorderDoc = JsonSerializer.Deserialize<HistoryPatchDocument>(
            File.ReadAllText(ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, reorderNode.RelativePath)),
            ProjectPersistenceService.Options)!;
        Assert.AreEqual("ExecuteProjectEdit.ReorderClipEffectProviders", reorderDoc.RpcOperation);
        Assert.IsTrue(reorderDoc.Forward.Any(op => op.Op == HistoryPatchOpKinds.ReorderClipEffectProviders));
        Assert.IsNotNull(reorderDoc.BeforeValues);

        await client.UndoAsync();
        var afterUndoOrder = ProjectPersistenceService.Decode<DraftStructureJSON>((await client.GetProjectStateAsync()).TimelineJson)
            .Clips[0].EffectProviders!.Select(p => p.Id).ToArray();
        CollectionAssert.AreEqual(new[] { p1, p2, p3, p4 }, afterUndoOrder);

        // 2. Combined multi-remove (indices 1 & 2: p2 & p3), add (p5), update (p1), reorder ([p4, p5, p1]) + null/empty StaticFields
        var beforeState = MakeState("fx");
        beforeState.Timeline.Clips[0].EffectProviders =
        [
            MakeProvider(p1, "P1", enabled: true, fields: new() { ["Strength"] = 1.0 }),
            MakeProvider(p2, "P2"),
            MakeProvider(p3, "P3"),
            MakeProvider(p4, "P4", fields: null)
        ];
        var afterState = beforeState.DeepClone();
        afterState.Timeline.Clips[0].EffectProviders =
        [
            MakeProvider(p4, "P4", fields: new()),
            MakeProvider(p5, "P5"),
            MakeProvider(p1, "P1-Updated", enabled: false, fields: null)
        ];

        var patch = ProjectHistoryPatchCodec.BuildPatch(beforeState, afterState);
        Assert.IsTrue(patch.HasChanges);
        Assert.IsTrue(patch.CanPatch, "Combined EffectProviders add/remove/update/reorder should be patchable.");
        Assert.IsNotNull(patch.BeforeValues, "Combined EffectProviders patch should be reversible.");

        var forwardReplay = beforeState.DeepClone();
        ProjectHistoryPatchCodec.ApplyOps(forwardReplay, patch.Forward);
        Assert.IsFalse(ProjectHistoryPatchCodec.HasStateChanges(forwardReplay, afterState));
        CollectionAssert.AreEqual(new[] { p4, p5, p1 }, forwardReplay.Timeline.Clips[0].EffectProviders!.Select(p => p.Id).ToArray());

        var reverseReplay = afterState.DeepClone();
        ProjectHistoryPatchCodec.ApplyOps(reverseReplay, patch.BeforeValues);
        Assert.IsFalse(ProjectHistoryPatchCodec.HasStateChanges(reverseReplay, beforeState));
        CollectionAssert.AreEqual(new[] { p1, p2, p3, p4 }, reverseReplay.Timeline.Clips[0].EffectProviders!.Select(p => p.Id).ToArray());
    }

    private static string CreateMinimalProject(string parentDir)
    {
        var root = Path.Combine(parentDir, $"proj-{Guid.NewGuid():N}.pjfc");
        Directory.CreateDirectory(root);
        var project = new ProjectJSONStructure
        {
            ProjectName = "TestProject",
            ProjectUniqueId = Guid.CreateVersion7(),
            RelativeWidth = 1920,
            RelativeHeight = 1080,
            TargetFrameRate = 30,
            NormallyExited = true
        };
        File.WriteAllText(Path.Combine(root, "project.pjfc"), ProjectPersistenceService.Encode(project));
        File.WriteAllText(Path.Combine(root, "timeline.json"), ProjectPersistenceService.Encode(new DraftStructureJSON()));
        File.WriteAllText(Path.Combine(root, "assets.json"), "[]");
        return root;
    }

    private static void WriteLegacySlot(string projectRoot, Guid id, Guid previous, string reason)
    {
        var path = Path.Combine(projectRoot, "saveSlots", $"slot_{id}");
        Directory.CreateDirectory(path);
        var draft = new DraftStructureJSON { SnapshotID = id, PreviousSnapshot = previous, SavedAt = DateTime.Now, ChangeReason = reason, Clips = [new ClipDraftDTO { Id = Guid.NewGuid(), Name = reason, Duration = 30 }] };
        File.WriteAllText(Path.Combine(path, "timeline.json"), ProjectPersistenceService.Encode(draft));
        File.WriteAllText(Path.Combine(path, "assets.json"), "[]");
    }

    private static async Task<T> SendAsync<T>(ProjectManagementService service, ProjectManagementOperation op, ProjectManagementRequest payload)
    {
        var response = await service.DispatchAsync(new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            OperationCode = (int)op,
            Payload = RenderRpcSerializer.Serialize(payload),
        });
        Assert.IsNull(response.Error, response.Error?.Message);
        return RenderRpcSerializer.Deserialize<T>(response.Payload);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-hist-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { } }
    }
}
