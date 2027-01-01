using System.Text;
using Microsoft.Data.Sqlite;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ResourceHistoryServiceTests
{
    private static string CreateMinimalProject(string root)
    {
        var projectRoot = Path.Combine(root, "Proj.pjfc");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "project.pjfc"),
            $$"""{"ProjectUniqueId":"{{Guid.NewGuid():D}}","ProjectName":"TestProj","TargetFrameRate":30,"TargetWidth":1920,"TargetHeight":1080,"NormallyExited":true}""");
        File.WriteAllText(Path.Combine(projectRoot, "timeline.json"),
            """{"Clips":[],"SoundTracks":[],"MutedTracks":[],"Duration":0,"AudioDuration":0}""");
        File.WriteAllText(Path.Combine(projectRoot, "assets.json"), "[]");
        return projectRoot;
    }

    [TestMethod]
    public async Task ResourceHistoryIsOptInAndDoesNotCreateDirectoryWhenDisabled()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        var projectRoot = CreateMinimalProject(dir.Path);
        Directory.CreateDirectory(userDataRoot);

        await using var host = new EditingServerHost(projectRoot, userDataRoot);
        await using var editing = host.ConnectGui("optin-test");
        await editing.OpenProjectAsync(new() { ProjectRoot = projectRoot });
        var client = new ProjectResourceClient(editing);

        var pkg = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle, 1, "NoHistStyle", "desc",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":1}"u8.ToArray() });

        await client.UploadAsync(new() { Scope = "global", Kind = ProjectResourceKinds.TextStyle, Name = "NoHistStyle", Description = "desc" }, pkg);
        await client.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "NoHistStyle", Description = "desc" }, pkg);

        var globalHistoryDir = ResourceHistoryService.BuildHistoryRoot(userDataRoot);
        var projectHistoryDir = ResourceHistoryService.BuildHistoryRoot(ProjectResourceService.GetProjectResourcesRoot(projectRoot));
        Assert.IsFalse(Directory.Exists(globalHistoryDir));
        Assert.IsFalse(Directory.Exists(projectHistoryDir));
        Assert.IsFalse((await client.GetHistoryStatusAsync("global")).Enabled);
        Assert.IsFalse((await client.GetHistoryStatusAsync("project")).Enabled);
    }

    [TestMethod]
    public async Task ResourceHistorySupportsStandaloneUndoRedoRestoreAndGc()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        Directory.CreateDirectory(userDataRoot);

        await using var host = new EditingServerHost(root: null, userDataRoot: userDataRoot);
        await using var editing = host.ConnectGui("res-standalone-hist");
        var client = new ProjectResourceClient(editing);

        var status = await client.SetHistoryEnabledAsync("global", enabled: true);
        Assert.IsTrue(status.Enabled);
        Assert.IsTrue(Directory.Exists(status.HistoryRoot));
        Assert.IsTrue(File.Exists(Path.Combine(status.HistoryRoot, ResourceHistoryIndexDatabase.FileName)));

        var pkg1 = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle, 1, "Style1", "v1",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":1}"u8.ToArray() });
        var pkg2 = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle, 1, "Style2", "v2",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"v\":2}"u8.ToArray() });

        var r1 = await client.UploadAsync(new() { Scope = "global", Kind = ProjectResourceKinds.TextStyle, Name = "Style1", Description = "v1" }, pkg1);
        await client.UploadAsync(new() { Scope = "global", Kind = ProjectResourceKinds.TextStyle, Name = "Style2", Description = "v2", ReplaceId = r1.Id }, pkg2);

        var graph = await client.ReadHistoryAsync("global");
        Assert.AreEqual(2, graph.Nodes.Count);
        Assert.IsTrue(graph.Status.CanUndo);

        var undoStatus = await client.UndoHistoryAsync("global");
        Assert.IsTrue(undoStatus.CanRedo);
        var downloaded1 = ProjectResourceClient.ReadPackage(await client.DownloadPackageAsync("global", r1.Id));
        Assert.AreEqual("{\"v\":1}", Encoding.UTF8.GetString(downloaded1.Files[ProjectResourceKinds.TextStylePayload]));

        await client.RedoHistoryAsync("global");
        var downloaded2 = ProjectResourceClient.ReadPackage(await client.DownloadPackageAsync("global", r1.Id));
        Assert.AreEqual("{\"v\":2}", Encoding.UTF8.GetString(downloaded2.Files[ProjectResourceKinds.TextStylePayload]));

        var oldestNode = graph.Nodes.OrderBy(n => n.SavedAtUtc).First();
        await client.DeleteHistoryNodesAsync("global", [oldestNode.Id]);
        var afterDelete = await client.ReadHistoryAsync("global");
        Assert.AreEqual(1, afterDelete.Nodes.Count);

        var cleared = await client.ClearHistoryAsync("global", disableAfterClear: true);
        Assert.IsFalse(cleared.Enabled);
        Assert.IsFalse(Directory.Exists(cleared.HistoryRoot));
    }

    [TestMethod]
    public async Task MappingSnapshotAppearsInUnifiedHistoryGraphAndDetail()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        var projectRoot = CreateMinimalProject(dir.Path);
        Directory.CreateDirectory(userDataRoot);

        await using var host = new EditingServerHost(projectRoot, userDataRoot);
        await using var editing = host.ConnectGui("mapping-test");
        await editing.OpenProjectAsync(new() { ProjectRoot = projectRoot });
        var resClient = new ProjectResourceClient(editing);

        await resClient.SetHistoryEnabledAsync("project", enabled: true);

        var pkg = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle, 1, "MappedStyle", "desc",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = "{\"mapped\":true}"u8.ToArray() });
        await resClient.UploadAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle, Name = "MappedStyle", Description = "desc" }, pkg);

        var graph = await editing.GetHistoryGraphAsync();
        var mappingNode = graph.History.Nodes.Single(n => n.NodeKind == HistoryNodeKinds.Mapping);
        Assert.AreNotEqual(Guid.Empty, mappingNode.ResourceHistoryNodeId);

        var detail = ProjectHistoryReader.ReadNodeDetail(projectRoot, mappingNode.SnapshotId);
        Assert.IsNotNull(detail);
        Assert.AreEqual(HistoryNodeKinds.Mapping, detail.NodeKind);
        Assert.AreEqual(mappingNode.ResourceHistoryNodeId, detail.ResourceHistoryNodeId);
        Assert.IsTrue(detail.FileExists);
        Assert.IsTrue(detail.RelativePath.Contains("mapping_", StringComparison.OrdinalIgnoreCase));
        Assert.AreNotEqual(Guid.Empty, detail.ChangedByUserId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(detail.ChangedBy));
    }

    [TestMethod]
    public void ProjectHistoryIndexDatabaseMigratesSchemaV1ToV2AndAcceptsMappingNode()
    {
        using var dir = new TempDir();
        var historyRoot = Path.Combine(dir.Path, "history");
        Directory.CreateDirectory(historyRoot);
        var dbPath = Path.Combine(historyRoot, ProjectHistoryIndexDatabase.FileName);

        // Seed a legacy v1 schema database with the old CHECK constraint.
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta (key, value) VALUES ('schema_version', '1');
                CREATE TABLE nodes (
                    id TEXT PRIMARY KEY, parent_id TEXT, kind TEXT NOT NULL CHECK (kind IN ('snapshot', 'patch')),
                    base_snapshot_id TEXT NOT NULL, relative_path TEXT NOT NULL, saved_at_utc TEXT NOT NULL,
                    saved_at_local TEXT NOT NULL, change_reason TEXT NOT NULL DEFAULT '',
                    detailed_change_reason TEXT NOT NULL DEFAULT '', operator INTEGER NOT NULL DEFAULT 0,
                    operator_detail_name TEXT NOT NULL DEFAULT '', changed_by_user TEXT NOT NULL DEFAULT '',
                    changed_by_user_name TEXT NOT NULL DEFAULT '', rpc_domain TEXT NOT NULL DEFAULT '',
                    rpc_operation TEXT NOT NULL DEFAULT '', snapshot_reason TEXT NOT NULL DEFAULT '',
                    clip_count INTEGER NOT NULL DEFAULT 0, soundtrack_count INTEGER NOT NULL DEFAULT 0,
                    asset_count INTEGER NOT NULL DEFAULT 0, resource_count INTEGER NOT NULL DEFAULT 0,
                    duration INTEGER NOT NULL DEFAULT 0, audio_duration INTEGER NOT NULL DEFAULT 0,
                    file_size_bytes INTEGER NOT NULL DEFAULT 0, sha256 TEXT NOT NULL DEFAULT '', sequence INTEGER NOT NULL
                );
                CREATE TABLE pointers (sequence INTEGER PRIMARY KEY AUTOINCREMENT, node_id TEXT NOT NULL, is_dirty INTEGER NOT NULL, updated_at_utc TEXT NOT NULL);
                CREATE TABLE resource_versions (version_id TEXT PRIMARY KEY, resource_id TEXT NOT NULL, kind TEXT NOT NULL, content_hash TEXT NOT NULL, entry_kind TEXT NOT NULL, live_rel_path TEXT NOT NULL, archive_rel_path TEXT NOT NULL, location_state TEXT NOT NULL, ref_count INTEGER NOT NULL DEFAULT 1, created_at_utc TEXT NOT NULL);
                CREATE TABLE node_resource_refs (node_id TEXT NOT NULL, version_id TEXT NOT NULL, PRIMARY KEY (node_id, version_id));
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: false);
        Assert.AreEqual("2", db.ReadMeta(ProjectHistoryIndexDatabase.MetaSchemaVersion));

        var node = new HistoryIndexNode
        {
            Id = Guid.CreateVersion7(),
            ParentId = Guid.Empty,
            Kind = HistoryNodeKinds.Mapping,
            BaseSnapshotId = Guid.Empty,
            ProjectNodeId = Guid.NewGuid(),
            ResourceHistoryNodeId = Guid.NewGuid(),
            RelativePath = "2027/01/02/00/mapping_test.json",
            SavedAtUtc = DateTime.UtcNow,
            SavedAtLocal = DateTime.Now,
            ChangeReason = "Mapped"
        };
        db.InsertNodeAndAdvanceMeta(node, null, isDirty: true, resetSnapshotCounters: false);

        var loaded = db.GetNode(node.Id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(HistoryNodeKinds.Mapping, loaded.Kind);
        Assert.AreEqual(node.ProjectNodeId, loaded.ProjectNodeId);
        Assert.AreEqual(node.ResourceHistoryNodeId, loaded.ResourceHistoryNodeId);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-reshist-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { } }
    }
}
