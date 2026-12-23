using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed partial class AssetLibraryService
{
    internal string RequireGlobalRoot() => GlobalRoot ?? throw new InvalidOperationException("No global asset library is configured.");

    internal async Task<AssetLibraryResponse> ManageGlobalAsync(AssetLibraryRequest request, CancellationToken ct, string? ownerClientId)
    {
        if (request.Operation is AssetLibraryOperation.List or AssetLibraryOperation.Get or AssetLibraryOperation.FileInfo or AssetLibraryOperation.ReadFile)
        {
            var items = ReadDatabase();
            return request.Operation == AssetLibraryOperation.List ? new() { Json = Encode(items.Values.ToList()) }
                : await ReadAssetAsync(Find(items, request.AssetId), request, GlobalRoot, ct, ownerClientId).ConfigureAwait(false);
        }

        var root = RequireGlobalRoot();
        AssetItem? updated = null;
        AssetItem? previous = null;
        if (request.Operation == AssetLibraryOperation.Import)
            updated = await PrepareImportAsync(request, root, project: false, ct, ownerClientId: ownerClientId).ConfigureAwait(false);
        try
        {
            await using var writeLock = await LockDatabaseAsync(ct).ConfigureAwait(false);
            var items = ReadDatabase();
            previous = request.Operation == AssetLibraryOperation.Import
                ? string.IsNullOrEmpty(request.ReplaceId) ? null : Find(items, request.ReplaceId)
                : Find(items, request.AssetId);
            bool remove = request.Operation == AssetLibraryOperation.Remove;
            switch (request.Operation)
            {
                case AssetLibraryOperation.Import:
                    break;
                case AssetLibraryOperation.Rename:
                    updated = previous! with { Name = RequireName(request.Name) };
                    break;
                case AssetLibraryOperation.RegenerateThumbnail:
                    updated = previous! with { };
                    ProbeAndThumbnail(updated, root, project: false, ct);
                    break;
                case AssetLibraryOperation.SetProxy:
                    SetProxy(previous!, root, project: false, request.Proxy, ct);
                    return new() { Json = Encode(previous) };
                case AssetLibraryOperation.Remove:
                    items.Remove(request.AssetId);
                    break;
                default:
                    throw new ArgumentException("Unsupported global asset operation.");
            }
            if (!remove) items[updated!.AssetId!] = updated;
            ct.ThrowIfCancellationRequested();
            WriteDatabase(items);
            if (previous is not null)
            {
                if (previous.ThumbnailPath != updated?.ThumbnailPath && IsThumbnail(previous, root))
                    DeleteFile(previous.ThumbnailPath!);
                if ((request.DeleteFile || request.Operation == AssetLibraryOperation.Import) && !previous.IsReference
                    && previous.Path is { } oldPath && IsInside(root, oldPath)
                    && !items.Values.Any(a => ProjectAssetFile.PathComparer.Equals(a.Path, oldPath)))
                    DeleteFile(oldPath);
                if (remove || request.Operation == AssetLibraryOperation.Import && !request.Proxy)
                {
                    var proxy = ProxyPath(previous, root, project: false);
                    DeleteFile(proxy + ".ready");
                    DeleteFile(proxy);
                }
            }
            return new() { Json = Encode(remove ? previous : updated) };
        }
        catch
        {
            if (request.Operation == AssetLibraryOperation.Import && updated is not null) DiscardImport(updated, root, project: false);
            if (request.Operation == AssetLibraryOperation.RegenerateThumbnail && updated is not null
                && updated.ThumbnailPath != previous?.ThumbnailPath && IsThumbnail(updated, root))
                DeleteFile(updated.ThumbnailPath!);
            throw;
        }
    }

    internal async Task BuildTimelineThumbnailsAsync(string id, CancellationToken ct)
    {
        var video = Find(ReadDatabase(), id);
        if (media is null || video.AssetType != AssetType.Video || video.isInfiniteLength) return;
        var directory = Path.Combine(RequireGlobalRoot(), ".perAssetThumb", FileKey(id));
        var stamp = Path.Combine(directory, ".sourceHash");
        if (File.Exists(stamp) && await File.ReadAllTextAsync(stamp, ct).ConfigureAwait(false) == (video.SourceHash ?? "")) return;
        Directory.CreateDirectory(directory);
        if (video.FilePayloadId is { Length: > 0 } payloadId && filePayloads is not null)
        {
            var descriptor = await filePayloads.StatAsync(payloadId, null, ct).ConfigureAwait(false);
            media.WritePayloadTimelineThumbnails(video, directory,
                () => OpenPayloadStream(payloadId, null), descriptor.Length, ct);
        }
        else media.WriteAssetTimelineThumbnails(video, directory, ct);
        await File.WriteAllTextAsync(stamp, video.SourceHash ?? "", ct).ConfigureAwait(false);
    }

    internal async Task<AssetItem> PrepareImportAsync(AssetLibraryRequest request, string root, bool project, CancellationToken ct,
        AssetItem? shared = null, string? ownerClientId = null)
    {
        string? payloadId = !string.IsNullOrWhiteSpace(request.FilePayloadId) ? request.FilePayloadId : shared?.FilePayloadId;
        if (!string.IsNullOrWhiteSpace(payloadId))
            return await PrepareFilePayloadImportAsync(request, payloadId, root, project, ct, shared, ownerClientId).ConfigureAwait(false);
        string source = Path.GetFullPath(shared?.Path ?? request.SourcePath);
        string id = !string.IsNullOrEmpty(request.ReplaceId) ? request.ReplaceId :
            string.IsNullOrEmpty(request.ProjectAssetId) ? Guid.NewGuid().ToString() : request.ProjectAssetId;
        var type = shared?.AssetType ?? (request.AssetType == AssetType.Other ? AssetItem.GetAssetType(source) : request.AssetType);
        var asset = new AssetItem
        {
            AssetId = id, Name = string.IsNullOrWhiteSpace(request.Name) ? shared?.Name ?? Path.GetFileNameWithoutExtension(source) : RequireName(request.Name),
            AssetType = type, Path = source, IsReference = true, CreatedAt = DateTime.Now, Duration = 0,
            RemoteSource = request.RemoteSourceId == Guid.Empty ? null : new(request.RemoteSourceId, request.RemoteAssetId)
        };
        asset.ClipType = asset.GetClipMode();
        if (asset.RemoteSource is not null && (!project || request.Copy || string.IsNullOrWhiteSpace(request.RemoteAssetId)))
            throw new ArgumentException("A remote reference must be imported into a local project.");
        using (File.OpenRead(source)) { }
        try
        {
            if (request.Copy)
            {
                var directory = project ? Path.Combine(root, "asset") : root;
                var destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + SafeExtension(source));
                if (!ProjectMaintenanceService.IsProjectFile(root, destination))
                    throw new UnauthorizedAccessException("Invalid asset directory.");
                Directory.CreateDirectory(directory);
                if (request.UploadId != Guid.Empty)
                {
                    File.Move(source, destination);
                    asset.Path = destination;
                    asset.IsReference = false;
                }
                else
                {
                    await using var input = File.OpenRead(source);
                    await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    asset.Path = destination;
                    asset.IsReference = false;
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
            }
            ProbeAndThumbnail(asset, root, project, ct);
            asset.SourceHash = await HashServices.ComputeFileHashAsync(asset.Path!, null, ct).ConfigureAwait(false);
            if (request.Proxy) SetProxy(asset, root, project, enabled: true, ct);
            ct.ThrowIfCancellationRequested();
            return asset;
        }
        catch
        {
            DiscardImport(asset, root, project);
            throw;
        }
    }

    private async Task<AssetItem> PrepareFilePayloadImportAsync(AssetLibraryRequest request, string payloadId, string root,
        bool project, CancellationToken ct, AssetItem? shared, string? ownerClientId)
    {
        var registry = filePayloads ?? throw new FilePayloadUnavailableException();
        var descriptor = await registry.StatAsync(payloadId, ownerClientId, ct).ConfigureAwait(false);
        string id = !string.IsNullOrEmpty(request.ReplaceId) ? request.ReplaceId :
            string.IsNullOrEmpty(request.ProjectAssetId) ? Guid.NewGuid().ToString() : request.ProjectAssetId;
        var type = shared?.AssetType ?? (request.AssetType == AssetType.Other ? AssetItem.GetAssetType(descriptor.Name) : request.AssetType);
        var asset = new AssetItem
        {
            AssetId = id,
            Name = string.IsNullOrWhiteSpace(request.Name) ? shared?.Name ?? Path.GetFileNameWithoutExtension(descriptor.Name) : RequireName(request.Name),
            AssetType = type,
            Path = FilePayloadReference.CreatePath(payloadId),
            FilePayloadId = payloadId,
            IsReference = true,
            CreatedAt = DateTime.Now,
            Duration = 0,
            RemoteSource = request.RemoteSourceId == Guid.Empty ? null : new(request.RemoteSourceId, request.RemoteAssetId)
        };
        asset.ClipType = asset.GetClipMode();
        if (asset.RemoteSource is not null && (!project || request.Copy || string.IsNullOrWhiteSpace(request.RemoteAssetId)))
            throw new ArgumentException("A remote reference must be imported into a local project.");
        try
        {
            if (request.Copy)
            {
                var directory = project ? Path.Combine(root, "asset") : root;
                var destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + SafeExtension(descriptor.Name));
                if (!ProjectMaintenanceService.IsProjectFile(root, destination))
                    throw new UnauthorizedAccessException("Invalid asset directory.");
                Directory.CreateDirectory(directory);
                await using (var input = await registry.OpenReadAsync(payloadId, ownerClientId, ct).ConfigureAwait(false))
                await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                asset.Path = destination;
                asset.FilePayloadId = null;
                asset.IsReference = false;
                ProbeAndThumbnail(asset, root, project, ct);
                asset.SourceHash = await HashServices.ComputeFileHashAsync(destination, null, ct).ConfigureAwait(false);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                await ProbeFilePayloadAsync(asset, payloadId, descriptor.Length, ownerClientId, root, project, ct).ConfigureAwait(false);
                // Never download the whole file just to fingerprint a reference. The provider's
                // length + modification time is sufficient for thumbnail cache invalidation.
                asset.SourceHash = "payload:" + FilePayloadProviderRegistry.MakeETag(descriptor);
                if (request.Proxy) throw new NotSupportedException("Proxies are not available for referenced file payloads.");
            }
            ct.ThrowIfCancellationRequested();
            return asset;
        }
        catch
        {
            DiscardImport(asset, root, project);
            throw;
        }
    }

    private async Task ProbeFilePayloadAsync(AssetItem asset, string payloadId, long length, string? ownerClientId,
        string root, bool project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Stream Open() => OpenPayloadStream(payloadId, ownerClientId);
        if (media is null)
        {
            if (asset.AssetType == AssetType.Image) asset.ThumbnailPath = null;
            return;
        }
        media.ProbePayload(asset, Open, length);
        if (asset.AssetType == AssetType.Image)
        {
            var directory = ThumbnailDirectory(root, project);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{FileKey(asset.AssetId!)}.{Guid.NewGuid():N}.png");
            try
            {
                media.WritePayloadThumbnail(asset, path, Open, length);
                asset.ThumbnailPath = path;
            }
            catch (Exception ex)
            {
                DeleteFile(path);
                Logger.Log(ex, $"Generate thumbnail for '{asset.Name}'");
            }
            return;
        }
        if (asset.AssetType is not (AssetType.Video or AssetType.Audio or AssetType.Font)) return;
        var thumbnails = ThumbnailDirectory(root, project);
        Directory.CreateDirectory(thumbnails);
        var thumbnail = Path.Combine(thumbnails, $"{FileKey(asset.AssetId!)}.{Guid.NewGuid():N}.png");
        try
        {
            media.WritePayloadThumbnail(asset, thumbnail, Open, length);
            asset.ThumbnailPath = thumbnail;
        }
        catch (Exception ex)
        {
            DeleteFile(thumbnail);
            Logger.Log(ex, $"Generate thumbnail for '{asset.Name}'");
            if (asset.AssetType != AssetType.Audio || asset.ThumbnailPath is not null) throw;
        }
    }

    private Stream OpenPayloadStream(string payloadId, string? ownerClientId)
    {
        var registry = filePayloads ?? throw new FilePayloadUnavailableException();
        return registry.OpenReadAsync(payloadId, ownerClientId, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    internal async Task<AssetItem> RefreshRemoteAsync(AssetItem asset, string path, string root, CancellationToken ct)
    {
        if (asset.RemoteSource is null) throw new ArgumentException("The project asset has no remote source.");
        path = Path.GetFullPath(path);
        if (path == asset.Path && File.Exists(path)) return asset;
        var updated = asset with { Path = path, ThumbnailPath = null, IsReference = true, FilePayloadId = null };
        ProbeAndThumbnail(updated, root, project: true, ct);
        updated.SourceHash = await HashServices.ComputeFileHashAsync(path, null, ct).ConfigureAwait(false);
        return updated;
    }

    internal async Task<AssetItem> PrepareStagedImportAsync(string path, string name, string root, bool copy,
        Dictionary<string, string> pendingFiles, CancellationToken ct)
    {
        string source = Path.GetFullPath(path);
        string id = Guid.NewGuid().ToString();
        var asset = new AssetItem
        {
            AssetId = id, Path = source, IsReference = !copy, CreatedAt = DateTime.Now,
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(source) : name.Trim(),
            AssetType = AssetItem.GetAssetType(source)
        };
        asset.ClipType = asset.GetClipMode();
        using (File.OpenRead(source)) { }
        media?.ProbeAsset(asset);
        asset.SourceHash = await HashServices.ComputeFileHashAsync(source, null, ct).ConfigureAwait(false);
        if (copy)
        {
            asset.Path = Path.Combine(root, "asset", id + SafeExtension(source));
            pendingFiles.Add(asset.Path, source);
        }
        if (asset.AssetType == AssetType.Image) asset.ThumbnailPath = asset.Path;
        return asset;
    }

    internal void ProbeAndThumbnail(AssetItem asset, string root, bool project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(asset.Path)) throw new FileNotFoundException("Asset source was not found.", asset.Path);
        media?.ProbeAsset(asset);
        if (asset.AssetType == AssetType.Image && media is null)
        {
            asset.ThumbnailPath = asset.Path;
            return;
        }
        if (media is null || asset.AssetType is not (AssetType.Video or AssetType.Audio or AssetType.Font or AssetType.Image)) return;
        var directory = ThumbnailDirectory(root, project);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{FileKey(asset.AssetId!)}.{Guid.NewGuid():N}.png");
        try
        {
            media.WriteAssetThumbnail(asset, path);
            asset.ThumbnailPath = path;
        }
        catch (Exception ex)
        {
            DeleteFile(path);
            Logger.Log(ex, $"Generate thumbnail for '{asset.Name}'");
            if (asset.AssetType == AssetType.Image) asset.ThumbnailPath = asset.Path;
            else if (asset.AssetType != AssetType.Audio || asset.ThumbnailPath is not null) throw;
        }
    }

    internal void SetProxy(AssetItem asset, string root, bool project, bool enabled, CancellationToken ct)
    {
        if (asset.FilePayloadId is { Length: > 0 })
            throw new NotSupportedException("Proxies are not available for referenced file payloads.");
        if (asset.AssetType != AssetType.Video || string.IsNullOrWhiteSpace(asset.Path))
            throw new ArgumentException("Only video assets support proxies.");
        string path = ProxyPath(asset, root, project);
        if (!enabled)
        {
            if (File.Exists(path + ".ready")) File.Delete(path + ".ready");
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        if (media is null) throw new InvalidOperationException("The media encoder is unavailable.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.mp4";
        try
        {
            media.EncodeAssetProxy(asset.Path, temp);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            File.WriteAllText(path + ".ready", "");
        }
        finally { if (File.Exists(temp)) DeleteFile(temp); }
    }

    private static string ProxyPath(AssetItem asset, string root, bool project)
        => project ? Path.Combine(ProjectCachePaths.GetRoot(root), "proxy", $"{Path.GetFileNameWithoutExtension(asset.Path)}.proxy.mp4")
            : Path.Combine(root, ".proxy", $"{FileKey(asset.AssetId!)}.mp4");

    internal void DiscardImport(AssetItem asset, string root, bool project)
    {
        if (!asset.IsReference && asset.FilePayloadId is null && asset.Path is { } path && !path.StartsWith('#') && IsInside(root, path))
            DeleteFile(path);
        if (IsThumbnail(asset, root, project)) DeleteFile(asset.ThumbnailPath!);
    }

    internal static Task<AssetLibraryResponse> ReadAssetAsync(AssetItem asset, AssetLibraryRequest request, string? root,
        CancellationToken ct)
        => ReadAssetCoreAsync(null, asset, request, root, ct, null);

    internal Task<AssetLibraryResponse> ReadAssetAsync(AssetItem asset, AssetLibraryRequest request, string? root,
        CancellationToken ct, string? ownerClientId)
        => ReadAssetCoreAsync(this, asset, request, root, ct, ownerClientId);

    private static async Task<AssetLibraryResponse> ReadAssetCoreAsync(AssetLibraryService? service, AssetItem asset,
        AssetLibraryRequest request, string? root, CancellationToken ct, string? ownerClientId)
    {
        if (request.Operation == AssetLibraryOperation.Get) return new() { Json = Encode(asset) };
        if (!request.Thumbnail && asset.FilePayloadId is { Length: > 0 } payloadId)
            return await service!.ReadPayloadAsync(asset, payloadId, request, ownerClientId, ct).ConfigureAwait(false);
        string? path = request.Thumbnail ? asset.ThumbnailPath : asset.Path;
        if (string.IsNullOrWhiteSpace(path)) throw MissingAsset(request.AssetId);
        if (root is not null && !Path.IsPathFullyQualified(path)) path = Path.GetFullPath(path, root);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            long length = file.Length;
            var etag = FileETag(path, length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
            var result = new AssetLibraryResponse
            {
                Length = length, ETag = etag,
                FileName = request.Thumbnail ? Path.GetFileName(path) : DownloadName(asset.Name, path)
            };
            if (request.Operation == AssetLibraryOperation.FileInfo) return result;
            if (!string.Equals(request.ETag, etag, StringComparison.Ordinal))
                throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "The asset changed during transfer." });
            if (request.Offset < 0 || request.Offset >= length || request.Length is < 1 or > AssetLibraryRequest.ChunkBytes)
                throw new ArgumentException("Invalid asset read range.");
            file.Position = request.Offset;
            result.Content = new byte[(int)Math.Min(request.Length, length - request.Offset)];
            await file.ReadExactlyAsync(result.Content, ct).ConfigureAwait(false);
            return result;
        }
        catch (FileNotFoundException) { throw MissingAsset(request.AssetId); }
        catch (DirectoryNotFoundException) { throw MissingAsset(request.AssetId); }
    }

    private async Task<AssetLibraryResponse> ReadPayloadAsync(AssetItem asset, string payloadId, AssetLibraryRequest request,
        string? ownerClientId, CancellationToken ct)
    {
        var registry = filePayloads ?? throw new FilePayloadUnavailableException();
        var descriptor = await registry.StatAsync(payloadId, ownerClientId, ct).ConfigureAwait(false);
        long length = descriptor.Length;
        var etag = FilePayloadProviderRegistry.MakeETag(descriptor);
        var result = new AssetLibraryResponse
        {
            Length = length,
            ETag = etag,
            FileName = DownloadName(asset.Name, descriptor.Name)
        };
        if (request.Operation == AssetLibraryOperation.FileInfo) return result;
        if (!string.Equals(request.ETag, etag, StringComparison.Ordinal))
            throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "The asset changed during transfer." });
        if (request.Offset < 0 || request.Offset >= length || request.Length is < 1 or > AssetLibraryRequest.ChunkBytes)
            throw new ArgumentException("Invalid asset read range.");
        var response = await registry.ReadAsync(new()
        {
            Id = payloadId,
            Offset = request.Offset,
            Length = (int)Math.Min(request.Length, length - request.Offset),
            ETag = etag,
        }, ownerClientId, ct).ConfigureAwait(false);
        result.Content = response.Content;
        return result;
    }

    internal static string FileETag(string path, long length, DateTime lastWriteTimeUtc)
        => $"\"{length:x}-{lastWriteTimeUtc.Ticks:x}-{FileKey(path)}\"";

    internal static AssetItem Find(IReadOnlyDictionary<string, AssetItem> items, string id)
        => items.TryGetValue(id, out var asset) ? asset : throw MissingAsset(id);

    internal static RenderRpcException MissingAsset(string id)
        => new(new() { Code = RenderErrorCode.ArtifactNotFound, Message = $"Asset '{id}' was not found." });

    internal static string RequireName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.Trim();
    }

    internal static string SafeExtension(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length > 20 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("Invalid asset file extension.");
        return extension;
    }

    private static string DownloadName(string name, string path)
    {
        var fileName = new string(name.Select(c => char.IsControl(c) || c is '/' or '\\' ? '_' : c).Take(120).ToArray()).Trim();
        if (fileName.Length == 0) return Path.GetFileName(path);
        var extension = Path.GetExtension(path);
        return fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? fileName : fileName + extension;
    }

    internal static string FileKey(string value) => Guid.TryParseExact(value, "D", out _) || Guid.TryParseExact(value, "N", out _) ? value
        : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string ThumbnailDirectory(string root, bool project)
        => project ? Path.Combine(ProjectCachePaths.GetRoot(root), "thumbs", "assets") : Path.Combine(root, ".thumbnails");

    private static bool IsThumbnail(AssetItem asset, string root, bool project = false)
        => asset.ThumbnailPath is { } path && Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
            && ProjectAssetFile.PathComparer.Equals(Path.GetDirectoryName(path), ThumbnailDirectory(root, project))
            && (Path.GetFileName(path).StartsWith(FileKey(asset.AssetId!) + ".", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(path).StartsWith(asset.AssetId + ".", StringComparison.OrdinalIgnoreCase));
}
