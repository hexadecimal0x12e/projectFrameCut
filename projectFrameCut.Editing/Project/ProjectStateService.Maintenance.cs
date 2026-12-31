using System.Text.Json.Nodes;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService
{
    internal async Task<ProjectMaintenanceResponse> MaintainAsync(ProjectMaintenanceRequest request, string owner, CancellationToken ct,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        string root = _storage!.Root;
        switch (request.Operation)
        {
            case ProjectMaintenanceOperation.ReadMetadata:
                return new() { Json = ProjectPersistenceService.Encode(GetEffectiveProject(effectiveCaller)), Revision = GetEffectiveRevision(effectiveCaller) };
            case ProjectMaintenanceOperation.ReadWorkspace:
                return new() { State = GetState(effectiveCaller), Revision = GetEffectiveRevision(effectiveCaller) };
            case ProjectMaintenanceOperation.ReadHistory:
                return new() { History = GetHistory(effectiveCaller), Revision = GetEffectiveRevision(effectiveCaller) };
            case ProjectMaintenanceOperation.ListAssetFiles:
                return ProjectMaintenanceService.ListAssetFiles(_draft, _assets, root, _assetLibrary);
            case ProjectMaintenanceOperation.ReadStatistics:
                return ProjectMaintenanceService.ReadStatistics(_storage, _project, ct, _history);
            case ProjectMaintenanceOperation.ReadCover:
                return ProjectMaintenanceService.ReadCover(root, _project, _restrictedFiles);
            case ProjectMaintenanceOperation.ListExternalSources:
                return ProjectMaintenanceService.ReadSources(root);
            case ProjectMaintenanceOperation.RemoveExternalSource:
                RequireWritable();
                RequireMaster(effectiveCaller, "remove external sources");
                await ProjectExternalSourceDatabase.RemoveAsync(root, request.Id, ct).ConfigureAwait(false);
                return new();
            case ProjectMaintenanceOperation.BeginUpload:
                RequireWritable();
                RequireMaster(effectiveCaller, "upload project maintenance files");
                return new() { Id = _projectAssetUploads.Begin(root, request.Path, request.Length, owner, _sessionId) };
            case ProjectMaintenanceOperation.AppendUpload:
                RequireWritable();
                RequireMaster(effectiveCaller, "upload project maintenance files");
                await _projectAssetUploads.AppendAsync(request.Id, request.Offset, request.Content,
                    ProjectArtifactChunkRequest.MaxBytes, owner, ct).ConfigureAwait(false);
                return new();
            case ProjectMaintenanceOperation.CancelUpload:
                _projectAssetUploads.Remove(request.Id, owner);
                return new();
            case ProjectMaintenanceOperation.ImportExternalSource:
                RequireWritable();
                RequireMaster(effectiveCaller, "import external sources");
                return await ImportExternalSourceAsync(request.Id, owner, root, ct).ConfigureAwait(false);
            default:
                throw new ArgumentException("The operation is unavailable while the project is open in the editor.");
        }
    }

    private async Task<ProjectMaintenanceResponse> ImportExternalSourceAsync(Guid uploadId, string owner, string projectRoot, CancellationToken ct)
    {
        string upload = _projectAssetUploads.CompletedPath(uploadId, owner);
        string staging = Path.Combine(Path.GetDirectoryName(upload)!, $"extract-{Guid.NewGuid():N}");
        try
        {
            var package = ProjectResourceClient.ReadPackage(await File.ReadAllBytesAsync(upload, ct).ConfigureAwait(false));
            if (package.Manifest.Kind != ProjectResourceKinds.AssemblySource)
                throw new InvalidDataException("The uploaded resource is not an Assembly source package.");

            Directory.CreateDirectory(staging);
            foreach (var (relative, content) in package.Files)
            {
                var path = relative.Replace('\\', '/');
                if (Path.IsPathRooted(path) || path.Split('/').Any(x => x is "" or "." or ".."))
                    throw new InvalidDataException($"The package contains an invalid path: {relative}");
                var full = Path.GetFullPath(Path.Combine(staging, path.Replace('/', Path.DirectorySeparatorChar)));
                var prefix = Path.TrimEndingDirectorySeparator(staging) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException($"The package contains an invalid path: {relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, content, ct).ConfigureAwait(false);
            }

            var (manifest, _) = await ProjectExternalSourceDatabase.ValidateAsync(staging, cancellationToken: ct).ConfigureAwait(false);
            if (ProjectExternalSourceDatabase.Read(projectRoot).Assets.Any(x => x.Manifest.Id == manifest.Id))
                throw new InvalidOperationException($"Assembly source '{manifest.Name}' is already in the project.");

            var asset = await ProjectExternalSourceDatabase.ImportAsync(projectRoot, staging, cancellationToken: ct).ConfigureAwait(false);
            return new() { Json = ProjectPersistenceService.Encode(asset) };
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, true); }
                catch (Exception ex) { Logger.Log(ex, $"Clean external source staging directory '{staging}'."); }
            }
            _projectAssetUploads.Remove(uploadId, owner);
        }
    }

    internal async Task<ProjectEditResponse> ExecuteProjectEditWithUploadAsync(ProjectEditRequest request,
        EffectEditingService effects, IProjectEditingRuntime? runtime, string owner, CancellationToken ct,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        if (request.Kind is not (ProjectEditKind.RelinkAsset or ProjectEditKind.SetSettings))
            return await ExecuteProjectEditAsync(request, effects, runtime, ct, caller).ConfigureAwait(false);
        if (!_restrictedFiles && request.UploadId == Guid.Empty)
            return await ExecuteProjectEditAsync(request, effects, runtime, ct, caller).ConfigureAwait(false);

        RequireWritable();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        if (request.Kind == ProjectEditKind.SetSettings)
            RequireMaster(effectiveCaller, "change project settings");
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
            var result = await ExecuteProjectEditAsync(request, effects, runtime, ct, effectiveCaller).ConfigureAwait(false);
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
