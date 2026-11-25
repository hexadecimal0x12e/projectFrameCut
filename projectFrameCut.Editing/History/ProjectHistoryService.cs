using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ProjectHistoryService(ProjectPersistenceService storage)
{
    private readonly Dictionary<Guid, (string Path, CurrentSnapshotRecord Record)> _slots = new();

    internal void Load()
    {
        _slots.Clear();
        foreach (var path in storage.EnumerateSlots())
        {
            try
            {
                var draft = ProjectPersistenceService.Read<SnapshotMetadata>(Path.Combine(path, "timeline.json"));
                if (draft.SnapshotID != Guid.Empty)
                    _slots[draft.SnapshotID] = (path, new()
                    {
                        SnapshotID = draft.SnapshotID, PreviousSnapshot = draft.PreviousSnapshot, SlotName = Path.GetFileName(path),
                        SavedAt = draft.SavedAt, ChangeReason = draft.ChangeReason,
                        ChangedByUser = draft.ChangedByUser, ChangedByUserDisplayName = draft.ChangedByUserDisplayName
                    });
            }
            catch (Exception ex) { Logger.Log(ex, $"Read history slot {path}"); }
        }
    }

    private sealed class SnapshotMetadata
    {
        public Guid SnapshotID { get; set; }
        public Guid PreviousSnapshot { get; set; }
        public DateTime SavedAt { get; set; }
        public string ChangeReason { get; set; } = "";
        public Guid ChangedByUser { get; set; }
        public string ChangedByUserDisplayName { get; set; } = "";
    }

    internal void Add(string path, DraftStructureJSON draft)
        => _slots[draft.SnapshotID] = (path, ProjectSnapshotStore.CreateRecord(draft, Path.GetFileName(path), true));

    internal string? Find(Guid id) => _slots.TryGetValue(id, out var slot) ? slot.Path : null;
    internal IEnumerable<Guid> NewestFirst => _slots.OrderByDescending(x => x.Value.Record.SavedAt.ToUniversalTime()).Select(x => x.Key);

    internal Guid Previous(ProjectJSONStructure project, Guid id) =>
        project.SnapshotIDMapping.TryGetValue(id, out var entry) && _slots.ContainsKey(entry.Previous)
            ? entry.Previous : Guid.Empty;

    internal Guid Next(ProjectJSONStructure project, Guid id) =>
        project.SnapshotIDMapping.TryGetValue(id, out var entry)
            ? entry.Next.Where(_slots.ContainsKey).OrderByDescending(x => _slots[x].Record.SavedAt.ToUniversalTime()).FirstOrDefault()
            : Guid.Empty;

    internal static void Link(ProjectJSONStructure project, DraftStructureJSON draft)
    {
        project.SnapshotIDMapping[draft.SnapshotID] = new() { Previous = draft.PreviousSnapshot };
        if (project.SnapshotIDMapping.TryGetValue(draft.PreviousSnapshot, out var previous)
            && !previous.Next.Contains(draft.SnapshotID))
            previous.Next.Add(draft.SnapshotID);
    }

    internal void Delete(ProjectJSONStructure project, Guid id)
    {
        if (Find(id) is { } path) ProjectPersistenceService.DeleteSlot(path);
        _slots.Remove(id);
        if (project.SnapshotIDMapping.Remove(id, out var entry)
            && project.SnapshotIDMapping.TryGetValue(entry.Previous, out var previous))
            previous.Next.Remove(id);
    }

    internal void Prune(ProjectJSONStructure project, HashSet<Guid> protectedIds, int maximum)
    {
        while (maximum >= 0 && project.SnapshotIDMapping.Count > maximum)
        {
            var leaf = project.SnapshotIDMapping.Where(x => x.Value.Next.Count == 0 && !protectedIds.Contains(x.Key))
                .OrderBy(x => _slots.TryGetValue(x.Key, out var slot) ? slot.Record.SavedAt.ToUniversalTime() : DateTime.MinValue)
                .Select(x => x.Key).FirstOrDefault();
            if (leaf == Guid.Empty) break;
            Delete(project, leaf);
        }
    }

    internal HistoryGraphResponse GetGraph(ProjectJSONStructure project, Guid id)
    {
        var currentPath = new HashSet<Guid>();
        for (var cursor = id; cursor != Guid.Empty && currentPath.Add(cursor)
            && project.SnapshotIDMapping.TryGetValue(cursor, out var entry); cursor = entry.Previous) { }

        var nodes = project.SnapshotIDMapping.Select(x =>
        {
            var record = _slots.GetValueOrDefault(x.Key).Record;
            return new ProjectHistoryNode
            {
                SnapshotId = x.Key, PreviousSnapshotId = x.Value.Previous, NextSnapshotIds = [.. x.Value.Next],
                SavedAtUtc = record is null || record.SavedAt == default ? default : record.SavedAt.ToUniversalTime(),
                ChangeReason = record?.ChangeReason ?? "",
                ChangedBy = string.IsNullOrWhiteSpace(record?.ChangedByUserDisplayName) ? "Anonymous" : record.ChangedByUserDisplayName,
                ChangedByUserId = record?.ChangedByUser ?? Guid.Empty, IsCurrentSnapshot = x.Key == id
            };
        }).OrderByDescending(x => x.SavedAtUtc == default ? DateTime.MaxValue : x.SavedAtUtc)
            .ThenByDescending(x => x.SnapshotId.ToString()).ToList();

        return new()
        {
            History = new()
            {
                State = new() { CurrentSnapshotId = id, CanUndo = Previous(project, id) != Guid.Empty, CanRedo = Next(project, id) != Guid.Empty },
                Nodes = nodes
            },
            Edges = nodes.SelectMany(n => n.NextSnapshotIds.Select(next => new HistoryGraphLink
            {
                From = n.SnapshotId, To = next, IsCurrentPath = currentPath.Contains(n.SnapshotId) && currentPath.Contains(next)
            })).ToList()
        };
    }
}

public static class ProjectHistoryReader
{
    public static HistoryGraphResponse Read(string root)
    {
        var storage = new ProjectPersistenceService(root);
        var project = storage.ReadProject();
        var history = new ProjectHistoryService(storage);
        history.Load();
        return history.GetGraph(project, project.LastSnapshotID);
    }
}
