using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectHistoryServiceTests
{
    [TestMethod]
    public void LoadAddLinkNavigateAndGetGraphWorkOnBranchingHistory()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var project = new ProjectJSONStructure();
        var history = new ProjectHistoryService(storage);

        var t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var root = AddSlot(storage, history, project, Guid.NewGuid(), Guid.Empty, t0, "init");
        var branchA = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(1), "branchA");
        var branchB = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(2), "branchB");

        // Reload from disk to verify Load() reads metadata accurately.
        var reloaded = new ProjectHistoryService(storage);
        reloaded.Load();

        Assert.IsNotNull(reloaded.Find(root.SnapshotID));
        CollectionAssert.AreEqual(
            new[] { branchB.SnapshotID, branchA.SnapshotID, root.SnapshotID },
            reloaded.NewestFirst.ToArray());

        Assert.AreEqual(Guid.Empty, reloaded.Previous(project, root.SnapshotID));
        Assert.AreEqual(root.SnapshotID, reloaded.Previous(project, branchA.SnapshotID));
        // Next selects the newest child branch.
        Assert.AreEqual(branchB.SnapshotID, reloaded.Next(project, root.SnapshotID));

        var graph = reloaded.GetGraph(project, branchA.SnapshotID);
        Assert.IsTrue(graph.History.State.CanUndo);
        Assert.IsFalse(graph.History.State.CanRedo);
        Assert.AreEqual(branchA.SnapshotID, graph.History.State.CurrentSnapshotId);

        var rootToA = graph.Edges.Single(e => e.From == root.SnapshotID && e.To == branchA.SnapshotID);
        var rootToB = graph.Edges.Single(e => e.From == root.SnapshotID && e.To == branchB.SnapshotID);
        Assert.IsTrue(rootToA.IsCurrentPath);
        Assert.IsFalse(rootToB.IsCurrentPath);
    }

    [TestMethod]
    public void DeleteRemovesSlotDirectoryAndUnlinksFromParent()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var project = new ProjectJSONStructure();
        var history = new ProjectHistoryService(storage);

        var t0 = DateTime.UtcNow;
        var root = AddSlot(storage, history, project, Guid.NewGuid(), Guid.Empty, t0, "init");
        var child = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(1), "child");
        var childPath = history.Find(child.SnapshotID)!;

        history.Delete(project, child.SnapshotID);

        Assert.IsFalse(Directory.Exists(childPath));
        Assert.IsNull(history.Find(child.SnapshotID));
        Assert.IsFalse(project.SnapshotIDMapping.ContainsKey(child.SnapshotID));
        CollectionAssert.DoesNotContain(project.SnapshotIDMapping[root.SnapshotID].Next, child.SnapshotID);
    }

    [TestMethod]
    public void PruneRemovesOldestUnprotectedLeavesOnly()
    {
        using var dir = new TempDir();
        var storage = new ProjectPersistenceService(dir.Path);
        var project = new ProjectJSONStructure();
        var history = new ProjectHistoryService(storage);

        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var root = AddSlot(storage, history, project, Guid.NewGuid(), Guid.Empty, t0, "root");
        var oldLeaf = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(1), "oldLeaf");
        var protectedLeaf = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(2), "protectedLeaf");
        var mid = AddSlot(storage, history, project, Guid.NewGuid(), root.SnapshotID, t0.AddMinutes(3), "mid");
        var tip = AddSlot(storage, history, project, Guid.NewGuid(), mid.SnapshotID, t0.AddMinutes(4), "tip");

        var protectedIds = new HashSet<Guid> { protectedLeaf.SnapshotID };
        history.Prune(project, protectedIds, maximum: 3);

        // oldLeaf is removed first; then tip (newest unprotected leaf) since root/mid have children and protectedLeaf is protected.
        Assert.IsNull(history.Find(oldLeaf.SnapshotID));
        Assert.IsNull(history.Find(tip.SnapshotID));
        Assert.IsNotNull(history.Find(root.SnapshotID));
        Assert.IsNotNull(history.Find(protectedLeaf.SnapshotID));
        Assert.IsNotNull(history.Find(mid.SnapshotID));
        Assert.HasCount(3, project.SnapshotIDMapping);
    }

    private static DraftStructureJSON AddSlot(ProjectPersistenceService storage, ProjectHistoryService history,
        ProjectJSONStructure project, Guid id, Guid previous, DateTime savedAt, string reason)
    {
        var draft = new DraftStructureJSON
        {
            SnapshotID = id,
            PreviousSnapshot = previous,
            SavedAt = savedAt,
            ChangeReason = reason,
            ChangedByUserDisplayName = "Tester",
        };
        var path = storage.SlotPath(id);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "timeline.json"), ProjectPersistenceService.Encode(draft));
        history.Add(path, draft);
        ProjectHistoryService.Link(project, draft);
        return draft;
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-hist-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
