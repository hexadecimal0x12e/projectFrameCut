using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing;

public static class StandaloneProjectEditing
{
    public static async Task SaveSettingsAsync(string root, string projectPath, ProjectJSONStructure project, JsonSerializerOptions options)
    {
        await WriteFilesAsync(new()
        {
            [projectPath] = JsonSerializer.Serialize(project, options),
            [Path.Combine(root, ProjectJSONStructure.SnapshotMappingFileName)] = JsonSerializer.Serialize(project.SnapshotIDMapping, options)
        }).ConfigureAwait(false);
    }

    public static async Task SaveRelinkAsync(string root, string projectPath, DraftStructureJSON draft, List<AssetItem> assets, string changeReason,
        JsonSerializerOptions options, ProjectJSONStructure? project = null)
    {
        project ??= JsonSerializer.Deserialize<ProjectJSONStructure>(File.ReadAllText(projectPath), options)
            ?? throw new InvalidDataException("Project metadata is invalid.");
        project.SnapshotIDMapping = ProjectJSONStructure.LoadSnapshotMapping(root, options);
        if (project.SnapshotIDMapping.Count == 0)
            project.SnapshotIDMapping = ProjectJSONStructure.RebuildSnapshotMappingFromSlots(root, options);
        draft.PreviousSnapshot = draft.SnapshotID;
        draft.SnapshotID = Guid.NewGuid();
        draft.SavedAt = DateTime.Now;
        draft.ChangeReason = changeReason;
        project.LastSnapshotID = draft.SnapshotID;
        project.LastChanged = draft.SavedAt;
        project.NormallyExited = true;
        project.SnapshotIDMapping[draft.SnapshotID] = new() { Previous = draft.PreviousSnapshot };
        if (project.SnapshotIDMapping.TryGetValue(draft.PreviousSnapshot, out var previous)) previous.Next.Add(draft.SnapshotID);
        string slotName = $"slot_{draft.SnapshotID}";
        string slotPath = System.IO.Path.Combine(root, "saveSlots", slotName);
        var record = ProjectSnapshotStore.CreateRecord(draft, slotName, false);
        record.Sequence = (ProjectSnapshotStore.ReadCurrentRecords(root, options, out _).FirstOrDefault()?.Sequence ?? 0) + 1;
        record.UpdatedAtUtc = DateTime.UtcNow;
        var writes = new Dictionary<string, string>
        {
            [System.IO.Path.Combine(slotPath, "timeline.json")] = JsonSerializer.Serialize(draft, options),
            [System.IO.Path.Combine(slotPath, "assets.json")] = JsonSerializer.Serialize(assets, options),
            [System.IO.Path.Combine(root, "timeline.json")] = JsonSerializer.Serialize(draft, options),
            [System.IO.Path.Combine(root, "assets.json")] = JsonSerializer.Serialize(assets, options),
            [System.IO.Path.Combine(root, ProjectJSONStructure.SnapshotMappingFileName)] = JsonSerializer.Serialize(project.SnapshotIDMapping, options),
            [projectPath] = JsonSerializer.Serialize(project, options),
            [System.IO.Path.Combine(root, "saveSlots", $"current-{(record.Sequence - 1) % ProjectSnapshotStore.CurrentSnapshotSlotCount}.json")] = JsonSerializer.Serialize(record, options)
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
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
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
