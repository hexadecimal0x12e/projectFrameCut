using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing;

public static class StandaloneProjectEditing
{
    public static async Task SaveSettingsAsync(string root, string projectPath, ProjectJSONStructure project, JsonSerializerOptions options)
    {
        var writes = new Dictionary<string, string>
        {
            [projectPath] = JsonSerializer.Serialize(project, options)
        };
        var historyRoot = Path.Combine(root, ProjectHistoryService.HistoryDirectoryName);
        if (!ProjectHistoryIndexDatabase.Exists(historyRoot))
            writes[Path.Combine(root, ProjectJSONStructure.SnapshotMappingFileName)] = JsonSerializer.Serialize(project.SnapshotIDMapping, options);
        await WriteFilesAsync(writes).ConfigureAwait(false);
    }

    public static async Task SaveRelinkAsync(string root, string projectPath, DraftStructureJSON draft, List<AssetItem> assets, string changeReason,
        JsonSerializerOptions options, ProjectJSONStructure? project = null)
    {
        project ??= JsonSerializer.Deserialize<ProjectJSONStructure>(File.ReadAllText(projectPath), options)
            ?? throw new InvalidDataException("Project metadata is invalid.");

        var storage = new ProjectPersistenceService(root);
        if (ProjectHistoryMigration.DetectLegacy(root).Needed)
            await ProjectHistoryMigration.MigrateAsync(root).ConfigureAwait(false);

        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate(readOnly: false, preferredCurrentId: project.LastSnapshotID);

        var parentId = draft.SnapshotID != Guid.Empty && history.Exists(draft.SnapshotID)
            ? draft.SnapshotID
            : (project.LastSnapshotID != Guid.Empty && history.Exists(project.LastSnapshotID) ? project.LastSnapshotID : Guid.Empty);
        var state = new HistoryMaterializedState
        {
            Project = HistoryProjectMetadata.Capture(project, draft),
            Timeline = JsonSerializer.Deserialize<DraftStructureJSON>(JsonSerializer.Serialize(draft, options), options)!,
            Assets = JsonSerializer.Deserialize<List<AssetItem>>(JsonSerializer.Serialize(assets, options), options)!,
            Resources = [],
            ResourceRevision = 0
        };
        var node = await history.CommitChangeAsync(
            parentId, state,
            new HistoryCommitMetadata(ChangeReason: changeReason, RpcDomain: HistoryDomains.Project, RpcOperation: "Standalone.SaveRelink"),
            isDirty: false,
            skipIfNoDiff: false).ConfigureAwait(false);
        if (node is not null)
        {
            draft.SnapshotID = node.Id;
            draft.PreviousSnapshot = node.ParentId;
            draft.SavedAt = node.SavedAtLocal;
            draft.ChangeReason = changeReason;
        }
        project.LastSnapshotID = draft.SnapshotID;
        project.LastChanged = draft.SavedAt;
        project.NormallyExited = true;

        var writes = new Dictionary<string, string>
        {
            [Path.Combine(root, "timeline.json")] = JsonSerializer.Serialize(draft, options),
            [Path.Combine(root, "assets.json")] = JsonSerializer.Serialize(assets, options),
            [projectPath] = JsonSerializer.Serialize(project, options),
        };
        await WriteFilesAsync(writes).ConfigureAwait(false);
    }

    private static async Task WriteFilesAsync(Dictionary<string, string> writes)
    {
        var originals = new Dictionary<string, string?>();
        var committed = new List<string>();
        try
        {
            foreach (var (path, json) in writes)
            {
                originals[path] = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path + ".tmp", json);
                File.Move(path + ".tmp", path, true);
                committed.Add(path);
            }
        }
        catch
        {
            foreach (var path in committed.AsEnumerable().Reverse())
            {
                var json = originals[path];
                if (json is null) File.Delete(path);
                else await File.WriteAllTextAsync(path, json);
            }
            throw;
        }
        finally
        {
            foreach (var path in originals.Keys)
                if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
        }
    }
}
