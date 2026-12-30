using System.IO.Compression;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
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

        // Import resource v1 into project scope
        var pkgV1 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV1", "desc",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":1}"u8.ToArray() });
        var rec1 = await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV1", Description = "desc" }, pkgV1);
        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
        var nodeImport = db.ReadStateMeta().CurrentNodeId;

        // Replace resource with v2 -> old v1 moved into history/files/
        var pkgV2 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV2", "desc2",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":2}"u8.ToArray() });
        var rec2 = await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV2", Description = "desc2", ReplaceId = rec1.Id }, pkgV2);
        var nodeReplaceV2 = db.ReadStateMeta().CurrentNodeId;
        Assert.IsTrue(Directory.Exists(Path.Combine(historyRoot, "files")));
        Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(historyRoot, "files"), "*", SearchOption.AllDirectories).Any());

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

        // Branch from v1 by replacing with v3 (triggers branch_divergence snapshot)
        var pkgV3 = ProjectResourceClient.BuildPackage(ProjectResourceKinds.TextStyle, 1, "StyleV3", "desc3",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":3}"u8.ToArray() });
        await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "StyleV3", Description = "desc3", ReplaceId = rec1.Id }, pkgV3);
        var nodeV3 = db.ReadStateMeta().CurrentNodeId;
        Assert.AreEqual(HistoryNodeKinds.Snapshot, db.GetNode(nodeV3)!.Kind);
        Assert.AreEqual(HistorySnapshotReasons.BranchDivergence, db.GetNode(nodeV3)!.SnapshotReason);

        // Restore back to v2 branch -> v2 bytes intact
        await client.RestoreSnapshotAsync(nodeReplaceV2);
        var v2Pkg = ProjectResourceClient.ReadPackage(await resClient.DownloadPackageAsync("project", rec1.Id));
        Assert.AreEqual("{\"v\":2}", System.Text.Encoding.UTF8.GetString(v2Pkg.Files[ProjectResourceKinds.TextStylePayload]));

        // Delete resource -> moved into history/files/, Undo restores it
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
        Assert.HasCount(2, graph.History.Nodes);
        Assert.AreEqual(n1.Id, graph.History.State.CurrentSnapshotId);

        var read = ProjectHistoryStore.ReadForRender(projectRoot, project, ProjectPersistenceService.Options, $"snapshot:{n1.Id}");
        Assert.AreEqual("ro1", read.Timeline.Clips[0].Name);

        Assert.AreEqual(corruptPayload, File.ReadAllText(dbPath));
        Assert.AreEqual(0, Directory.GetFiles(storage.HistoryRoot, "index.sqlite.corrupt.*").Length);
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
