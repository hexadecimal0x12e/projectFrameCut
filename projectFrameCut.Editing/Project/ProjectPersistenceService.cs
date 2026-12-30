using System.Text.Json;
using System.Text.Json.Serialization;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ProjectPersistenceService(string root)
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal string Root { get; } = root;
    internal string SlotsRoot => Path.Combine(Root, "saveSlots");
    internal string HistoryRoot => Path.Combine(Root, ProjectHistoryService.HistoryDirectoryName);
    internal string HistoryIndexPath => Path.Combine(HistoryRoot, ProjectHistoryIndexDatabase.FileName);
    internal bool HasHistoryIndex => ProjectHistoryIndexDatabase.Exists(HistoryRoot);
    internal string ProjectPath => Path.Combine(Root, "project.pjfc");

    internal static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new InvalidDataException($"Invalid {typeof(T).Name}.");
    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Options);

    internal ProjectJSONStructure ReadProject()
    {
        var path = File.Exists(ProjectPath) ? ProjectPath : Path.Combine(Root, "project.json");
        var project = Read<ProjectJSONStructure>(path);
        if (!HasHistoryIndex)
        {
            try { project.SnapshotIDMapping = ProjectJSONStructure.LoadSnapshotMapping(Root, Options); }
            catch (Exception ex) { Logger.Log(ex, "Read snapshot mapping"); }
            foreach (var (id, entry) in ProjectJSONStructure.RebuildSnapshotMappingFromSlots(Root, Options))
            {
                if (!project.SnapshotIDMapping.TryGetValue(id, out var existing) || existing is null)
                    project.SnapshotIDMapping[id] = entry;
                else
                {
                    existing.Previous = entry.Previous;
                    existing.Next = (existing.Next ?? []).Union(entry.Next).ToList();
                }
            }
        }
        return project;
    }

    internal void MigrateLegacyProjectFile()
    {
        var legacy = Path.Combine(Root, "project.json");
        if (!File.Exists(ProjectPath) && File.Exists(legacy)) File.Move(legacy, ProjectPath);
    }

    internal (DraftStructureJSON Draft, List<AssetItem> Assets) ReadTimeline(string directory, Guid expected = default)
    {
        if (expected == Guid.Empty && !File.Exists(Path.Combine(directory, ProjectSnapshotStore.ManifestFileName))
            && !File.Exists(Path.Combine(directory, "assets.json")))
            throw new FileNotFoundException("Invalid project timeline.", Path.Combine(directory, "assets.json"));
        var (draft, assets) = ProjectSnapshotStore.ReadSlot(directory, expected, Options);
        if (draft.Clips is null || draft.SoundTracks is null || draft.Clips.Any(c => c is null)
            || draft.SoundTracks.Any(t => t is null) || expected != Guid.Empty && draft.SnapshotID != expected)
            throw new InvalidDataException("Invalid project timeline.");
        _ = assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!);
        return (draft, assets);
    }

    internal (DraftStructureJSON Draft, List<AssetItem> Assets)? TryReadTimeline(string directory, Guid expected = default)
    {
        try { return ReadTimeline(directory, expected); }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Read project timeline from {directory}");
            return null;
        }
    }

    internal IEnumerable<string> EnumerateSlots() => Directory.Exists(SlotsRoot)
        ? Directory.EnumerateDirectories(SlotsRoot, "slot_*") : [];

    internal string SlotPath(Guid id) => Path.Combine(SlotsRoot, $"slot_{id}");

    internal static T Read<T>(string path) => Decode<T>(File.ReadAllText(path));

    internal static async Task WriteAsync<T>(string path, T data, JsonSerializerOptions? options = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, data, options ?? Options).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    internal async Task WriteTimelineAsync(string path, DraftStructureJSON draft, List<AssetItem> assets)
    {
        await WriteAsync(Path.Combine(path, "timeline.json"), draft).ConfigureAwait(false);
        await WriteAsync(Path.Combine(path, "assets.json"), assets).ConfigureAwait(false);
    }

    internal Task<SnapshotManifest> WriteSnapshotAsync(string path, DraftStructureJSON draft, List<AssetItem> assets)
        => ProjectSnapshotStore.WriteSlotAsync(SlotsRoot, path, draft, assets, Options);

    internal Task<CurrentSnapshotRecord> UpdateSnapshotPreviousAsync(string path, Guid previousSnapshot)
        => ProjectSnapshotStore.UpdatePreviousSnapshotAsync(path, previousSnapshot, Options);

    internal Task UpdateSnapshotSettingsIfMissingAsync(string path, ProjectSettingsSnapshot settings)
        => ProjectSnapshotStore.UpdateSettingsIfMissingAsync(SlotsRoot, path, settings, Options);

    internal int CollectGarbage() => ProjectSnapshotStore.CollectGarbage(SlotsRoot, Options);

    internal async Task WriteProjectAsync(ProjectJSONStructure project)
    {
        await WriteAsync(ProjectPath, project).ConfigureAwait(false);
        if (!HasHistoryIndex)
            await WriteMappingAsync(project).ConfigureAwait(false);
    }

    internal Task WriteMappingAsync(ProjectJSONStructure project)
        => WriteAsync(Path.Combine(Root, ProjectJSONStructure.SnapshotMappingFileName), project.SnapshotIDMapping);

    internal List<CurrentSnapshotRecord> ReadPointers(out bool invalid)
        => ProjectSnapshotStore.ReadCurrentRecords(Root, Options, out invalid);

    internal async Task<CurrentSnapshotRecord> WritePointerAsync(DraftStructureJSON draft, string slotName, bool dirty)
    {
        var record = ProjectSnapshotStore.CreateRecord(draft, slotName, dirty);
        record.Sequence = (ReadPointers(out _).FirstOrDefault()?.Sequence ?? 0) + 1;
        record.UpdatedAtUtc = DateTime.UtcNow;
        await WriteAsync(Path.Combine(SlotsRoot, $"current-{(record.Sequence - 1) % ProjectSnapshotStore.CurrentSnapshotSlotCount}.json"), record)
            .ConfigureAwait(false);
        return record;
    }

    internal static void DeleteSlot(string path) => ProjectSnapshotStore.DeleteSlotFiles(path);
}
