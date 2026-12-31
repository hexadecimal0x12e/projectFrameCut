#if !HEADLESS
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

internal sealed class RemoteRenderStateRelay(RemoteServerConnection? server, string route, string token,
    EditingClient editing, EditingProjectState initial, string projectRoot, string projectId,
    bool preferLocalMedia = false, bool allowAdditionalEditingPipes = false, bool ownsEditing = true) : IRpcDispatcher, IAsyncDisposable
{
    private readonly RemoteAssetCache _cache = new(MauiProgram.DataPath);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RenderProjectStateResponse? _state;
    private IReadOnlyDictionary<string, string> _paths = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, (string ETag, string Path)> _files = new Dictionary<string, (string, string)>();

    internal IReadOnlyDictionary<string, string> CachedSources => Volatile.Read(ref _paths);

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        try
        {
            switch ((EditingOperation)request.OperationCode)
            {
                case EditingOperation.GetRenderProjectState:
                    var state = await GetStateAsync(RenderRpcSerializer.Deserialize<RenderProjectStateRequest>(request.Payload), cancellationToken).ConfigureAwait(false);
                    return ProjectManagementService.Reply(request, state);
                case EditingOperation.GetProjectHistory:
                    return ProjectManagementService.Reply(request, await editing.GetProjectHistoryAsync(cancellationToken).ConfigureAwait(false));
                case EditingOperation.ProjectResources:
                {
                    var resourceRequest = RenderRpcSerializer.Deserialize<ProjectResourceRequest>(request.Payload);
                    if (resourceRequest.Operation is not (ProjectResourceOperation.ListLibraries
                        or ProjectResourceOperation.Query or ProjectResourceOperation.Get
                        or ProjectResourceOperation.ReadPackage or ProjectResourceOperation.GetPreview))
                        return ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "This endpoint allows only read-only resource queries.");
                    return ProjectManagementService.Reply(request, await editing.SendResourceAsync(resourceRequest, cancellationToken).ConfigureAwait(false));
                }
                case EditingOperation.CreateAdditionalPipe when allowAdditionalEditingPipes:
                    var forward = new RenderRequestEnvelope
                    {
                        RequestId = Guid.NewGuid(),
                        ProtocolVersion = RenderProtocol.CurrentVersion,
                        ClientId = editing.ClientId,
                        OperationCode = request.OperationCode,
                        Payload = request.Payload,
                    };
                    var response = await editing.DispatchAsync(forward, cancellationToken).ConfigureAwait(false);
                    response.RequestId = request.RequestId;
                    return response;
                default:
                    return ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "This endpoint serves render state.");
            }
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested) Logger.Log(ex, "Read remote render state");
            return ProjectManagementService.Failure(request, ex);
        }
    }

    private async Task<RenderProjectStateResponse> GetStateAsync(RenderProjectStateRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            request.ProjectRoot = initial.ProjectRoot;
            if (request.SessionId != Guid.Empty && request.SessionId != initial.Version.SessionId)
                throw new RenderRpcException(new() { Code = RenderErrorCode.SessionNotFound, Message = "The editing session has changed." });
            request.SessionId = initial.Version.SessionId;
            request.IncludeMedia = true;
            request.PreferLocalMedia = preferLocalMedia;
            for (int attempt = 0; ; attempt++)
            {
                request.KnownRevision = _state?.Revision ?? 0;
                var state = await editing.GetRenderProjectStateAsync(request, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(state.TimelineJson)) _state = state;
                var snapshot = _state ?? throw new InvalidDataException("Remote editing did not return a render snapshot.");
                try
                {
                    var cached = preferLocalMedia
                        ? state.CachedMedia ?? throw new InvalidDataException("The editing server did not return local render media.")
                        : await CacheMediaAsync(state.Media, ct).ConfigureAwait(false);
                    if (_paths.Count != cached.Paths.Count || cached.Paths.Any(pair => _paths.GetValueOrDefault(pair.Key) != pair.Value))
                        Volatile.Write(ref _paths, cached.Paths);
                    return new()
                    {
                        SessionId = state.SessionId, Revision = state.Revision,
                        ProjectJson = snapshot.ProjectJson, TimelineJson = snapshot.TimelineJson, CachedMedia = cached
                    };
                }
                catch (RenderRpcException ex) when (attempt == 0 && ex.Error.Code == RenderErrorCode.VersionConflict) { }
                catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<CachedRenderMedia> CacheMediaAsync(List<RenderMediaFile> media, CancellationToken ct)
    {
        var files = new ConcurrentDictionary<string, (string ETag, string Path)>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(media.DistinctBy(file => file.Id), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (file, cancellation) =>
            {
                if (file.Id.Length != 64 || !file.Id.All(Uri.IsHexDigit) || string.IsNullOrEmpty(file.ETag))
                    throw new InvalidDataException("Remote editing returned an invalid render media entry.");
                if (_files.TryGetValue(file.Id, out var existing) && existing.ETag == file.ETag && File.Exists(existing.Path))
                {
                    files[file.Id] = existing;
                    return;
                }
                var path = await server!.SendAsync((address, download) => _cache.DownloadAsync(new Uri(address, route), token,
                    server.CacheServerId, file.Id, thumbnail: false, download, progress: null,
                    projectId: projectId, expectedETag: file.ETag), replayable: true, cancellation).ConfigureAwait(false);
                files[file.Id] = (file.ETag, path);
            }).ConfigureAwait(false);

        _files = files;
        var cached = new CachedRenderMedia();
        foreach (var file in media.Where(file => file.Source.Length > 0)) cached.Paths[file.Source] = files[file.Id].Path;
        var snapshots = media.Where(file => file.ProjectRelativePath.Length > 0).DistinctBy(file => file.ProjectRelativePath)
            .OrderBy(file => file.ProjectRelativePath, StringComparer.Ordinal).ToArray();
        if (snapshots.Length == 0) return cached;

        cached.SnapshotVersion = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', snapshots.Select(file => $"{file.ProjectRelativePath}\t{file.ETag}")))));
        var root = ProjectCachePaths.ResolvePath(projectRoot, $"cache/references/{cached.SnapshotVersion}");
        foreach (var file in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(root, file.ProjectRelativePath));
            if (!file.ProjectRelativePath.StartsWith("references/", StringComparison.Ordinal) ||
                !ProjectCachePaths.IsUnder(path, Path.Combine(root, "references")))
                throw new InvalidDataException("Remote editing returned an invalid snapshot path.");
            if (File.Exists(path)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var source = new FileStream(files[file.Id].Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await source.CopyToAsync(output, ct).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return cached;
    }

    public ValueTask DisposeAsync() => ownsEditing ? editing.DisposeAsync() : ValueTask.CompletedTask;
}
#endif
