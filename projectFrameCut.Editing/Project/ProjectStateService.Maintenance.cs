using System.Text.Json.Nodes;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService
{
    internal async Task<ProjectMaintenanceResponse> MaintainAsync(ProjectMaintenanceRequest request, string owner, CancellationToken ct)
    {
        RequireProject();
        string root = _storage!.Root;
        switch (request.Operation)
        {
            case ProjectMaintenanceOperation.ReadMetadata:
                return new() { Json = ProjectPersistenceService.Encode(_project), Revision = _revision };
            case ProjectMaintenanceOperation.ReadWorkspace:
                return new() { State = GetState(), Revision = _revision };
            case ProjectMaintenanceOperation.ReadHistory:
                return new() { History = _history!.GetGraph(_project, _draft.SnapshotID), Revision = _revision };
            case ProjectMaintenanceOperation.ListAssetFiles:
                return ProjectMaintenanceService.ListAssetFiles(_draft, _assets, root, _assetLibrary);
            case ProjectMaintenanceOperation.ReadStatistics:
                return ProjectMaintenanceService.ReadStatistics(_storage, _project, ct);
            case ProjectMaintenanceOperation.ReadCover:
                return ProjectMaintenanceService.ReadCover(root, _project, _restrictedFiles);
            case ProjectMaintenanceOperation.ListExternalSources:
                return ProjectMaintenanceService.ReadSources(root);
            case ProjectMaintenanceOperation.RemoveExternalSource:
                RequireWritable();
                await ProjectExternalSourceDatabase.RemoveAsync(root, request.Id, ct).ConfigureAwait(false);
                return new();
            case ProjectMaintenanceOperation.BeginUpload:
                RequireWritable();
                return new() { Id = _projectAssetUploads.Begin(root, request.Path, request.Length, owner, _sessionId) };
            case ProjectMaintenanceOperation.AppendUpload:
                RequireWritable();
                await _projectAssetUploads.AppendAsync(request.Id, request.Offset, request.Content,
                    ProjectArtifactChunkRequest.MaxBytes, owner, ct).ConfigureAwait(false);
                return new();
            case ProjectMaintenanceOperation.CancelUpload:
                _projectAssetUploads.Remove(request.Id, owner);
                return new();
            default:
                throw new ArgumentException("The operation is unavailable while the project is open in the editor.");
        }
    }

    internal async Task<ProjectEditResponse> ExecuteProjectEditWithUploadAsync(ProjectEditRequest request,
        EffectEditingService effects, IProjectEditingRuntime? runtime, string owner, CancellationToken ct)
    {
        if (request.Kind is not (ProjectEditKind.RelinkAsset or ProjectEditKind.SetSettings))
            return await ExecuteProjectEditAsync(request, effects, runtime, ct).ConfigureAwait(false);
        if (!_restrictedFiles && request.UploadId == Guid.Empty)
            return await ExecuteProjectEditAsync(request, effects, runtime, ct).ConfigureAwait(false);

        RequireWritable();
        bool cover = request.Kind == ProjectEditKind.SetSettings;
        var parameters = JsonNode.Parse(request.ParametersJson)?.AsObject() ?? throw new ArgumentException("Invalid project settings.");
        if (request.UploadId == Guid.Empty)
        {
            if (!cover || parameters.ContainsKey("CoverFilePath"))
                throw new ArgumentException("Upload the file before applying it to a remote project.");
            return await ExecuteProjectEditAsync(request, effects, runtime, ct).ConfigureAwait(false);
        }
        if (request.BatchId != Guid.Empty) throw new ArgumentException("Uploads are applied in a single project edit.");
        string upload = _projectAssetUploads.CompletedPath(request.UploadId, owner);
        string? moved = null;
        try
        {
            if (cover)
            {
                if (new FileInfo(upload).Length > 32 * 1024 * 1024 || AssetItem.GetAssetType(upload) != AssetType.Image)
                    throw new ArgumentException("The cover must be an image no larger than 32 MiB.");
                parameters["CoverFilePath"] = upload;
            }
            else
            {
                string folder = Path.Combine(_storage!.Root, "assets", "uploads");
                string destination = Path.Combine(folder, Path.GetFileName(upload));
                if (!ProjectMaintenanceService.IsProjectFile(_storage.Root, destination))
                    throw new UnauthorizedAccessException("Invalid project asset directory.");
                Directory.CreateDirectory(folder);
                File.Move(upload, destination);
                moved = destination;
                parameters["ReplacementPath"] = destination;
                parameters.Remove("ThumbnailPath");
            }
            request.ParametersJson = parameters.ToJsonString();
            var result = await ExecuteProjectEditAsync(request, effects, runtime, ct).ConfigureAwait(false);
            moved = null;
            return result;
        }
        finally
        {
            if (moved is not null) DeleteUploadFile(moved);
            _projectAssetUploads.Remove(request.UploadId, owner);
        }
    }

    private static void DeleteUploadFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean project upload"); }
    }
}
