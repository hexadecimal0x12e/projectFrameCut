using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using ProtoBuf;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

public enum ProjectMaintenanceOperation
{
    ReadMetadata, ReadWorkspace, ReadHistory, ReadStatistics, ListAssetFiles, ReadCover, ApplySettings,
    UpdateVersionMetadata, ResetProperties, RebuildHistory, ClearHistory, DeleteSnapshots, RestoreSnapshot,
    SaveWorkspace, RelinkAsset, ListExternalSources, RemoveExternalSource, BeginUpload, AppendUpload, CancelUpload,
    ImportExternalSource
}

[ProtoContract]
public sealed class ProjectMaintenanceRequest
{
    [ProtoMember(1)] public ProjectMaintenanceOperation Operation { get; set; }
    [ProtoMember(2)] public string Json { get; set; } = "";
    [ProtoMember(3)] public string AssetsJson { get; set; } = "";
    [ProtoMember(4)] public string Reason { get; set; } = "";
    [ProtoMember(5)] public string Path { get; set; } = "";
    [ProtoMember(6)] public string ReplacementPath { get; set; } = "";
    [ProtoMember(7)] public List<Guid> SnapshotIds { get; set; } = [];
    [ProtoMember(8)] public Guid Id { get; set; }
    [ProtoMember(9)] public byte[] Content { get; set; } = [];
    [ProtoMember(10)] public long Offset { get; set; }
    [ProtoMember(11)] public long Length { get; set; }
    [ProtoMember(12)] public long ExpectedRevision { get; set; }
}

[ProtoContract]
public sealed class ProjectMaintenanceResponse
{
    [ProtoMember(1)] public string Json { get; set; } = "";
    [ProtoMember(2)] public EditingProjectState? State { get; set; }
    [ProtoMember(3)] public HistoryGraphResponse? History { get; set; }
    [ProtoMember(4)] public byte[] Content { get; set; } = [];
    [ProtoMember(5)] public Guid Id { get; set; }
    [ProtoMember(6)] public long Revision { get; set; }
}

public sealed class DraftStatisticsSnapshot
{
    public Guid SnapshotId { get; init; }
    public Guid PreviousSnapshotId { get; init; }
    public DateTime SavedAt { get; init; }
    public string ChangeReason { get; init; } = "";
    public string ChangedBy { get; init; } = "";
    public Guid ChangedByUserId { get; init; }
    public ClipChangeOperatorKind Operator { get; init; }
    public string OperatorDetailName { get; init; } = "";
    public int ClipCount { get; init; }
    public int SoundtrackCount { get; init; }
    public uint Duration { get; init; }
}

public sealed class ProjectStatisticsInput
{
    public Guid ProjectId { get; init; }
    public DateTime EstimatedCreatedOn { get; init; }
    public int InvalidSnapshotCount { get; init; }
    public List<DraftStatisticsSnapshot> Snapshots { get; init; } = [];
}

public sealed class ProjectMaintenanceService : IRpcDispatcher, IAsyncDisposable
{
    private readonly ProjectOpenLock _openLock;
    private readonly ProjectPersistenceService _storage;
    private readonly AssetLibraryService _library;
    private readonly IProjectEditingRuntime? _runtime;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _closed;
    private long _revision = 1;

    public ProjectMaintenanceService(string root, string dataRoot, IProjectEditingRuntime? runtime)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The project was not found.");
        _openLock = ProjectOpenLock.Acquire(root);
        _storage = new(_openLock.Root);
        _library = new(dataRoot);
        _runtime = runtime;
    }

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        if (request.OperationCode != (int)EditingOperation.ProjectMaintenance)
            return ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "Use project maintenance operations.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var args = RenderRpcSerializer.Deserialize<ProjectMaintenanceRequest>(request.Payload);
            if (args.ExpectedRevision != 0 && args.ExpectedRevision != _revision)
                return ProjectManagementService.Error(request, RenderErrorCode.VersionConflict, "The project changed. Refresh and try again.");
            var result = await MaintainAsync(args, cancellationToken).ConfigureAwait(false);
            result.Revision = _revision;
            return ProjectManagementService.Reply(request, result);
        }
        catch (Exception ex) { return ProjectManagementService.Failure(request, ex); }
        finally { _gate.Release(); }
    }

    private async Task<ProjectMaintenanceResponse> MaintainAsync(ProjectMaintenanceRequest request, CancellationToken ct)
    {
        var root = _storage.Root;
        if (request.Operation == ProjectMaintenanceOperation.ListExternalSources) return ReadSources(root);
        if (request.Operation == ProjectMaintenanceOperation.RemoveExternalSource)
        {
            await ProjectExternalSourceDatabase.RemoveAsync(root, request.Id, ct).ConfigureAwait(false);
            _revision++;
            return new();
        }
        var project = _storage.ReadProject();
        var metadata = File.Exists(_storage.ProjectPath) ? _storage.ProjectPath : Path.Combine(root, "project.json");
        var hasHistoryIndex = _storage.HasHistoryIndex || ProjectHistoryIndexDatabase.HasHistoryJsonFiles(_storage.HistoryRoot);
        switch (request.Operation)
        {
            case ProjectMaintenanceOperation.ReadMetadata: return new() { Json = Encode(project) };
            case ProjectMaintenanceOperation.ReadHistory:
            {
                if (hasHistoryIndex)
                {
                    var history = new ProjectHistoryService(_storage);
                    history.OpenOrCreate(readOnly: true, preferredCurrentId: project.LastSnapshotID);
                    try
                    {
                        if (history.HasDatabase)
                            return new() { History = history.GetGraph(project.LastSnapshotID) };
                    }
                    finally { history.ReleaseDatabase(); }
                }
                return new() { History = ProjectHistoryStore.ReadLegacyGraph(root, project) };
            }
            case ProjectMaintenanceOperation.ReadStatistics: return ReadStatistics(_storage, project, ct);
            case ProjectMaintenanceOperation.ReadCover: return ReadCover(root, project, false);
            case ProjectMaintenanceOperation.ReadWorkspace:
                var (draft, assets) = _storage.ReadTimeline(root);
                return new() { State = Snapshot(project, draft, assets, root) };
            case ProjectMaintenanceOperation.ListAssetFiles:
                var (assetDraft, assetItems) = ProjectHistoryStore.ReadForRender(root, project, Options, "latest");
                return ListAssetFiles(assetDraft, assetItems, root, _library);
            case ProjectMaintenanceOperation.ApplySettings:
                using (var patch = JsonDocument.Parse(request.Json)) ProjectSettingsEditing.Apply(project, root, patch.RootElement);
                break;
            case ProjectMaintenanceOperation.UpdateVersionMetadata:
                var version = Decode<ProjectJSONStructure>(request.Json);
                project.LastOpenAPIBaseVersion = version.LastOpenAPIBaseVersion;
                project.LastOpenAppName = version.LastOpenAppName;
                project.LastOpenAppVersion = version.LastOpenAppVersion;
                project.LastOpenAppIdentifier = version.LastOpenAppIdentifier;
                break;
            case ProjectMaintenanceOperation.ResetProperties:
                project.Properties = [];
                project.UserDefinedProperties = [];
                break;
            case ProjectMaintenanceOperation.RebuildHistory:
                if (Directory.Exists(_storage.HistoryRoot))
                {
                    var db = new ProjectHistoryIndexDatabase(_storage.HistoryRoot);
                    var count = db.RebuildFromFiles(project.LastSnapshotID);
                    if (count == 0) throw new InvalidDataException("No valid history files found.");
                    var (currentId, _, _, _, _) = db.ReadStateMeta();
                    if (currentId != Guid.Empty) project.LastSnapshotID = currentId;
                }
                else
                {
                    project.SnapshotIDMapping = ProjectJSONStructure.RebuildSnapshotMappingFromSlots(root, Options);
                    if (project.SnapshotIDMapping.Count == 0) throw new InvalidDataException("No valid save slots found.");
                    if (!project.SnapshotIDMapping.ContainsKey(project.LastSnapshotID))
                        project.LastSnapshotID = project.SnapshotIDMapping.First(e => e.Value.Next.Count == 0).Key;
                }
                break;
            case ProjectMaintenanceOperation.ClearHistory:
                project.SnapshotIDMapping.Clear();
                project.LastSnapshotID = Guid.Empty;
                return await RemoveHistoryAsync([_storage.HistoryRoot, _storage.SlotsRoot], metadata, project).ConfigureAwait(false);
            case ProjectMaintenanceOperation.DeleteSnapshots:
            {
                if (hasHistoryIndex)
                {
                    var history = new ProjectHistoryService(_storage);
                    history.OpenOrCreate(readOnly: false, preferredCurrentId: project.LastSnapshotID);
                    history.DeleteNodesOffline(request.SnapshotIds, project.LastSnapshotID);
                    _revision++;
                    return new() { Json = Encode(project) };
                }
                var ids = request.SnapshotIds.Distinct().Where(id => id != Guid.Empty && id != project.LastSnapshotID).ToArray();
                foreach (var id in ids)
                {
                    if (!project.SnapshotIDMapping.Remove(id, out var removed)) continue;
                    if (project.SnapshotIDMapping.TryGetValue(removed.Previous, out var previous))
                    {
                        previous.Next.Remove(id);
                        foreach (var next in removed.Next)
                            if (!previous.Next.Contains(next)) previous.Next.Add(next);
                    }
                    foreach (var next in removed.Next)
                        if (project.SnapshotIDMapping.TryGetValue(next, out var child))
                            project.SnapshotIDMapping[next] = child with { Previous = removed.Previous };
                }
                var deletedResponse = await RemoveHistoryAsync(ids.Select(_storage.SlotPath), metadata, project).ConfigureAwait(false);
                ProjectSnapshotStore.CollectGarbage(_storage.SlotsRoot, Options);
                return deletedResponse;
            }
            case ProjectMaintenanceOperation.RestoreSnapshot:
            {
                DraftStructureJSON restored;
                List<AssetItem> restoredAssets;
                if (request.Id == ProjectHistoryService.OriginSnapshotId)
                {
                    var origin = HistoryMaterializedState.CreateOrigin(HistoryProjectMetadata.Capture(project));
                    restored = origin.Timeline;
                    restoredAssets = origin.Assets;
                    origin.Project.ApplyTo(project);
                }
                else if (hasHistoryIndex)
                {
                    var history = new ProjectHistoryService(_storage);
                    history.OpenOrCreate(readOnly: false, preferredCurrentId: project.LastSnapshotID);
                    var st = history.MaterializeState(request.Id, useCache: false, projectOverride: project);
                    restored = st.Timeline;
                    restoredAssets = st.Assets;
                    st.Project.ApplyTo(project);
                }
                else
                {
                    (restored, restoredAssets) = _storage.ReadTimeline(_storage.SlotPath(request.Id), request.Id);
                    restored.ProjectSettings?.ApplyTo(project);
                }
                await StandaloneProjectEditing.SaveRelinkAsync(root, metadata, restored, restoredAssets, request.Reason, Options, project).ConfigureAwait(false);
                _revision++;
                return new() { State = Snapshot(project, restored, restoredAssets, root) };
            }
            case ProjectMaintenanceOperation.SaveWorkspace:
                var saved = Decode<DraftStructureJSON>(request.Json);
                var savedAssets = Decode<List<AssetItem>>(request.AssetsJson);
                await StandaloneProjectEditing.SaveRelinkAsync(root, metadata, saved, savedAssets, request.Reason, Options).ConfigureAwait(false);
                _revision++;
                return new() { State = Snapshot(project, saved, savedAssets, root) };
            case ProjectMaintenanceOperation.RelinkAsset:
                var (timeline, currentAssets) = ProjectHistoryStore.ReadForRender(root, project, Options, "latest");
                var global = ReadGlobalAssets(_library);
                var file = ProjectAssetFile.Collect(timeline, currentAssets, root, global)
                    .FirstOrDefault(f => ProjectAssetFile.PathComparer.Equals(f.Path, request.Path))
                    ?? throw new FileNotFoundException("The asset reference was not found.");
                var runtime = _runtime ?? throw new InvalidOperationException("The source probe runtime is unavailable.");
                var replacement = runtime.ProbeReplacement(file, request.ReplacementPath);
                file.Remap(timeline, currentAssets, replacement, root, global);
                await StandaloneProjectEditing.SaveRelinkAsync(root, metadata, timeline, currentAssets, request.Reason, Options).ConfigureAwait(false);
                _revision++;
                return new() { State = Snapshot(project, timeline, currentAssets, root) };
            default: throw new ArgumentException("Unknown project maintenance operation.");
        }
        await StandaloneProjectEditing.SaveSettingsAsync(root, metadata, project, Options).ConfigureAwait(false);
        _revision++;
        return new() { Json = Encode(project) };
    }

    private async Task<ProjectMaintenanceResponse> RemoveHistoryAsync(IEnumerable<string> paths, string metadata, ProjectJSONStructure project)
    {
        var renamed = new List<(string Path, string Temporary)>();
        try
        {
            foreach (var path in paths)
            {
                if (!Directory.Exists(path)) continue;
                var temporary = Path.Combine(_storage.Root, $".projectFrameCut-history-{Guid.NewGuid():N}");
                Directory.Move(path, temporary);
                renamed.Add((path, temporary));
            }
            await StandaloneProjectEditing.SaveSettingsAsync(_storage.Root, metadata, project, Options).ConfigureAwait(false);
        }
        catch
        {
            foreach (var (path, temporary) in renamed) Directory.Move(temporary, path);
            throw;
        }
        _revision++;
        foreach (var (_, temporary) in renamed)
        {
            try { Directory.Delete(temporary, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean removed project history"); }
        }
        return new() { Json = Encode(project) };
    }

    private static EditingProjectState Snapshot(ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets, string root)
        => new() { ProjectRoot = root, ProjectJson = Encode(project), TimelineJson = Encode(draft), AssetsJson = Encode(assets) };

    internal static ProjectMaintenanceResponse ListAssetFiles(DraftStructureJSON draft, List<AssetItem> assets, string root, AssetLibraryService? library)
        => new() { Json = Encode(ProjectAssetFile.Collect(draft, assets, root, ReadGlobalAssets(library))) };

    private static Dictionary<string, AssetItem> ReadGlobalAssets(AssetLibraryService? library) =>
        library?.ReadGlobalAssets().Where(a => !string.IsNullOrWhiteSpace(a.AssetId)).DistinctBy(a => a.AssetId).ToDictionary(a => a.AssetId!) ?? [];

    internal static ProjectMaintenanceResponse ReadSources(string root) => new() { Json = Encode(ProjectExternalSourceDatabase.Read(root)) };

    internal static ProjectMaintenanceResponse ReadCover(string root, ProjectJSONStructure project, bool confined)
    {
        if (string.IsNullOrWhiteSpace(project.ThumbPath)) return new();
        string path = Path.GetFullPath(Path.Combine(root, project.ThumbPath));
        if (confined && !IsProjectFile(root, path)) return new();
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 32 * 1024 * 1024) return new();
        return new() { Content = File.ReadAllBytes(path) };
    }

    internal static bool IsProjectFile(string root, string path)
    {
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, ProjectOpenLock.PathComparison)) return false;
        return new FileInfo(path).LinkTarget is null
            && string.Equals(Path.GetDirectoryName(path), ProjectOpenLock.Canonicalize(Path.GetDirectoryName(path)!), ProjectOpenLock.PathComparison);
    }

    internal static ProjectMaintenanceResponse ReadStatistics(ProjectPersistenceService storage, ProjectJSONStructure project,
        CancellationToken ct, ProjectHistoryService? openHistory = null)
    {
        if (openHistory?.HasDatabase == true)
            return new() { Json = Encode(openHistory.BuildStatistics(project)) };
        if (storage.HasHistoryIndex || ProjectHistoryIndexDatabase.HasHistoryJsonFiles(storage.HistoryRoot))
        {
            var history = new ProjectHistoryService(storage);
            history.OpenOrCreate(readOnly: true, preferredCurrentId: project.LastSnapshotID);
            try
            {
                if (history.HasDatabase)
                    return new() { Json = Encode(history.BuildStatistics(project)) };
            }
            finally { history.ReleaseDatabase(); }
        }
        List<DraftStatisticsSnapshot> snapshots = [];
        int invalid = 0;
        foreach (var slot in storage.EnumerateSlots())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var manifest = ProjectSnapshotStore.ReadMetadata(slot, Options, includeCounts: true);
                if (manifest.SnapshotID == Guid.Empty) { invalid++; continue; }
                snapshots.Add(new()
                {
                    SnapshotId = manifest.SnapshotID, PreviousSnapshotId = manifest.PreviousSnapshot, SavedAt = manifest.SavedAt,
                    ChangeReason = manifest.ChangeReason?.Trim() ?? "", ChangedBy = manifest.ChangedByUserDisplayName?.Trim() ?? "",
                    ChangedByUserId = manifest.ChangedByUser, Operator = manifest.Operator, OperatorDetailName = manifest.OperatorDetailName?.Trim() ?? "",
                    ClipCount = manifest.ClipCount, SoundtrackCount = manifest.SoundtrackCount,
                    Duration = Math.Max(manifest.Duration, manifest.AudioDuration)
                });
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                invalid++;
                Logger.Log(ex, "Read project statistics");
            }
        }
        return new() { Json = Encode(new ProjectStatisticsInput
        {
            ProjectId = project.ProjectUniqueId, EstimatedCreatedOn = Directory.GetCreationTime(storage.Root),
            InvalidSnapshotCount = invalid, Snapshots = snapshots
        }) };
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _closed = true; _openLock.Dispose(); }
        finally { _gate.Release(); }
    }
}
