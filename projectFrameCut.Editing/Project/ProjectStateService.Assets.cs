using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System.Text.Json;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService
{
    private readonly AssetUploads _projectAssetUploads = new();
    private readonly AssetUploads _globalAssetUploads = new();
    private (long WriteTime, long Length) _globalAssetStamp;

    internal void ClearGlobalAssetUploads() => _globalAssetUploads.Clear();

    internal void ResolveAssetState(ApplyDraftStateRequest? request)
    {
        if (request is null || !(_restrictedFiles || request.UseServerAssets)) return;
        request.AssetsJson = Encode(_assets);
        request.GlobalAssets.Clear();
    }

    private async Task<object?> EditStagedAssetAsync(ProjectEditWorkspace workspace, ProjectEditKind kind, JsonElement args, CancellationToken ct)
    {
        if (_restrictedFiles) throw new UnauthorizedAccessException("Staging local files requires a local project.");
        if (kind == ProjectEditKind.RemoveProjectAsset)
        {
            var id = args.GetProperty("AssetId").GetString();
            var item = workspace.Assets.FirstOrDefault(a => a.AssetId == id) ?? throw AssetLibraryService.MissingAsset(id ?? "");
            workspace.Assets.Remove(item);
            if (item.Path is not null) workspace.PendingFiles.Remove(item.Path);
            return null;
        }

        var library = _assetLibrary ?? throw new InvalidOperationException("The asset library is unavailable.");
        string path = args.GetProperty("FilePath").GetString()!;
        string name = args.TryGetProperty("Name", out var value) ? value.GetString() ?? "" : "";
        bool copy = args.TryGetProperty("CopyToProject", out var mode) && mode.GetBoolean();
        var asset = await library.PrepareStagedImportAsync(path, name, _storage!.Root, copy, workspace.PendingFiles, ct).ConfigureAwait(false);
        if (asset.AssetType == AssetType.VectorComposition)
        {
            asset.Width = workspace.Project.RelativeWidth;
            asset.Height = workspace.Project.RelativeHeight;
        }
        workspace.Assets.Add(asset);
        return new { asset.AssetId, asset.Name, asset.Path };
    }

    internal async Task<AssetLibraryResponse> ManageAssetsAsync(AssetLibraryRequest request, string owner, CancellationToken ct)
    {
        var library = _assetLibrary ?? throw new InvalidOperationException("The asset library is unavailable.");
        if (request.Project)
        {
            RequireProject();
            if (request.EditingSessionId != Guid.Empty && request.EditingSessionId != _sessionId)
                throw new KeyNotFoundException("The editing session has changed.");
            if (request.RenderMedia) return await ReadRenderMediaAsync(request, ct).ConfigureAwait(false);
        }
        var operation = request.Operation;
        if (operation is AssetLibraryOperation.BeginUpload or AssetLibraryOperation.AppendUpload or AssetLibraryOperation.CancelUpload)
        {
            if (request.Project && operation != AssetLibraryOperation.CancelUpload) RequireWritable();
            var uploads = request.Project ? _projectAssetUploads : _globalAssetUploads;
            switch (operation)
            {
                case AssetLibraryOperation.BeginUpload:
                    return new()
                    {
                        UploadId = uploads.Begin(request.Project ? _storage!.Root : library.RequireGlobalRoot(), request.Name,
                            request.Length, owner, request.Project ? _sessionId : Guid.Empty)
                    };
                case AssetLibraryOperation.AppendUpload:
                    await uploads.AppendAsync(request, owner, ct).ConfigureAwait(false);
                    break;
                case AssetLibraryOperation.CancelUpload:
                    uploads.Remove(request.UploadId, owner);
                    break;
            }
            return new();
        }
        if (_restrictedFiles && (!string.IsNullOrEmpty(request.SourcePath) || request.RemoteSourceId != Guid.Empty
            || !string.IsNullOrEmpty(request.ProjectAssetId) || operation == AssetLibraryOperation.RefreshRemote))
            throw new UnauthorizedAccessException("This editing server requires an upload for external files.");

        var store = request.Project ? _projectAssetUploads : _globalAssetUploads;
        bool uploaded = operation == AssetLibraryOperation.Import && request.UploadId != Guid.Empty;
        try
        {
            if (uploaded)
            {
                request.SourcePath = store.CompletedPath(request.UploadId, owner);
                request.Copy = true;
            }
            return request.Project
                ? await ManageProjectAssetsAsync(library, request, owner, ct).ConfigureAwait(false)
                : await library.ManageGlobalAsync(request, ct, owner).ConfigureAwait(false);
        }
        finally { if (uploaded) store.Remove(request.UploadId, owner); }
    }

    private async Task<AssetLibraryResponse> ManageProjectAssetsAsync(AssetLibraryService library, AssetLibraryRequest request,
        string owner, CancellationToken ct)
    {
        var root = _storage!.Root;
        var operation = request.Operation;
        if (operation == AssetLibraryOperation.List) return new() { Json = Encode(_assets), Version = Version() };
        var assets = _assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        if (operation is AssetLibraryOperation.Get or AssetLibraryOperation.FileInfo or AssetLibraryOperation.ReadFile)
            return await library.ReadAssetAsync(AssetLibraryService.Find(assets, request.AssetId), request, root, ct, owner).ConfigureAwait(false);

        if (operation != AssetLibraryOperation.RefreshRemote) RequireWritable();
        if (_batch is not null || _projectEditBatch is not null) throw new InvalidOperationException("A project batch is active.");
        if (operation == AssetLibraryOperation.Import && request.RemoteSourceId != Guid.Empty
            && _assets.FirstOrDefault(a => a.RemoteSource == new RemoteAssetReference(request.RemoteSourceId, request.RemoteAssetId)) is { } existing)
        {
            request.AssetId = existing.AssetId!;
            request.Operation = operation = AssetLibraryOperation.RefreshRemote;
        }
        var importing = operation is AssetLibraryOperation.Import or AssetLibraryOperation.ImportShared;
        AssetItem? previous = importing
            ? string.IsNullOrEmpty(request.ReplaceId) ? null : AssetLibraryService.Find(assets, request.ReplaceId)
            : AssetLibraryService.Find(assets, request.AssetId);
        AssetItem updated;
        switch (operation)
        {
            case AssetLibraryOperation.Import:
            case AssetLibraryOperation.ImportShared:
                if (previous is null && assets.ContainsKey(request.ProjectAssetId))
                    throw new ArgumentException("The project asset ID already exists.");
                AssetItem? shared = null;
                if (operation == AssetLibraryOperation.ImportShared)
                {
                    shared = library.ReadGlobalAssets().FirstOrDefault(a => a.AssetId == request.AssetId)
                        ?? throw AssetLibraryService.MissingAsset(request.AssetId);
                    if (string.IsNullOrWhiteSpace(shared.Path)) throw AssetLibraryService.MissingAsset(request.AssetId);
                }
                updated = await library.PrepareImportAsync(request, root, project: true, ct, shared, owner).ConfigureAwait(false);
                if (updated.AssetType == AssetType.VectorComposition)
                {
                    updated.Width = _project.RelativeWidth;
                    updated.Height = _project.RelativeHeight;
                }
                break;
            case AssetLibraryOperation.Rename:
                updated = previous! with { Name = AssetLibraryService.RequireName(request.Name) };
                break;
            case AssetLibraryOperation.Remove:
                updated = previous!;
                break;
            case AssetLibraryOperation.RegenerateThumbnail:
                updated = previous! with { };
                library.ProbeAndThumbnail(updated, root, project: true, ct);
                break;
            case AssetLibraryOperation.SetProxy:
                library.SetProxy(previous!, root, project: true, request.Proxy, ct);
                return new() { Json = Encode(previous), Version = Version() };
            case AssetLibraryOperation.RefreshRemote:
                if (previous!.RemoteSource != new RemoteAssetReference(request.RemoteSourceId, request.RemoteAssetId))
                    throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "The remote asset source has changed." });
                updated = await library.RefreshRemoteAsync(previous!, request.SourcePath, root, ct).ConfigureAwait(false);
                if (ReferenceEquals(updated, previous)) return new() { Json = Encode(previous), Version = Version() };
                break;
            default:
                throw new ArgumentException("Unsupported project asset operation.");
        }

        await FlushPendingSaveIfNeededAsync().ConfigureAwait(false);
        var next = _assets.Where(a => !ReferenceEquals(a, previous)).ToList();
        if (operation != AssetLibraryOperation.Remove) next.Add(updated);
        _assets = next;
        if (_preview is { } preview)
        {
            var projected = preview.Assets.Where(a => a.AssetId != updated.AssetId).ToList();
            if (operation != AssetLibraryOperation.Remove) projected.Add(updated);
            _preview = (preview.Project, preview.Draft, projected);
        }
        Advance();
        if (!_readOnly)
        {
            _dirty = true;
            if (operation == AssetLibraryOperation.RefreshRemote)
            {
                _pendingChange = request.Change ?? new() { ChangeReason = "RefreshRemoteAsset", Detail = updated.Name };
                CancelScheduledSave();
                await SaveCoreAsync(noSlot: true, rpcDomain: HistoryDomains.Asset, rpcOperation: $"ManageAssets.{operation}").ConfigureAwait(false);
                _pendingChange = null;
            }
            else
            {
                _pendingChange = request.Change ?? new() { ChangeReason = $"ManageAssets.{operation}", Detail = updated.Name };
                CancelScheduledSave();
                await SaveCoreAsync(noSlot: request.Persist, rpcDomain: HistoryDomains.Asset, rpcOperation: $"ManageAssets.{operation}").ConfigureAwait(false);
                _pendingChange = null;
            }
        }
        return new() { Json = Encode(updated), Version = Version(true) };
    }

    private void RefreshGlobalAssetRevision()
    {
        if (_assetLibrary?.GlobalDatabasePath is not { } path) return;
        var file = new FileInfo(path);
        var stamp = file.Exists ? (file.LastWriteTimeUtc.Ticks, file.Length) : default;
        if (stamp == _globalAssetStamp) return;
        _globalAssetStamp = stamp;
        // Global asset changes invalidate the cached render state, but they are not
        // project edits. Advancing the project revision here makes the GUI monitor
        // mistake an asset refresh for an external project modification.
        _renderState = null;
        foreach (var ws in _slaveWorkspaces.Values)
            ws.RenderState = null;
    }
}
