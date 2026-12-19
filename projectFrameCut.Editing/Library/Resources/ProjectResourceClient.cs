using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace projectFrameCut.Editing;

public sealed class ProjectResourcePackageContent
{
    public ProjectResourcePackageManifest Manifest { get; init; } = new();
    public Dictionary<string, byte[]> Files { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Typed access to one editing connection's global and current-project libraries.</summary>
public sealed class ProjectResourceClient(EditingClient editing)
{
    private async Task<ProjectResourceResponse> SendAsync(ProjectResourceRequest request, CancellationToken ct)
        => await editing.SendResourceAsync(request, ct).ConfigureAwait(false);

    public async Task<List<ProjectResourceLibraryInfo>> ListLibrariesAsync(CancellationToken ct = default)
        => ProjectResourceJson.Decode<List<ProjectResourceLibraryInfo>>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.ListLibraries
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ProjectResourcePage> QueryAsync(ProjectResourceQuery query, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ProjectResourcePage>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.Query, Scope = query.Scope, Json = ProjectResourceJson.Encode(query)
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ProjectResourceRecord> GetAsync(string scope, Guid id, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ProjectResourceRecord>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.Get, Scope = scope, Id = id.ToString()
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ProjectResourceLibraryInfo> MutateAsync(string scope, ProjectResourceMutation mutation, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ProjectResourceLibraryInfo>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.Mutate, Scope = scope, Json = ProjectResourceJson.Encode(mutation)
        }, ct).ConfigureAwait(false)).Json);

    /// <summary>Scans the fixed category folders of the library and registers every resource folder it finds.</summary>
    public async Task<ProjectResourceScanResult> ScanAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ProjectResourceScanResult>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.Scan, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    /// <summary>Registers the resources of one directory. <paramref name="mode"/> is <c>copy</c> or <c>link</c>.</summary>
    public async Task<ProjectResourceScanResult> RegisterDirectoryAsync(string scope, string path, string mode = "copy",
        bool recursive = true, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ProjectResourceScanResult>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.RegisterDirectory, Scope = scope,
            Json = ProjectResourceJson.Encode(new ProjectResourceDirectoryImport { Path = path, Mode = mode, Recursive = recursive })
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ProjectResourceRecord> UploadAsync(ProjectResourceUpload upload, byte[] package, CancellationToken ct = default)
    {
        upload.Length = package.Length;
        upload.ContentHash = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
        var begin = await SendAsync(new()
        {
            Operation = ProjectResourceOperation.BeginUpload, Scope = upload.Scope, Json = ProjectResourceJson.Encode(upload)
        }, ct).ConfigureAwait(false);
        try
        {
            for (int offset = 0; offset < package.Length;)
            {
                int count = Math.Min(1024 * 1024, package.Length - offset);
                await SendAsync(new()
                {
                    Operation = ProjectResourceOperation.AppendUpload, UploadId = begin.UploadId, Offset = offset,
                    Content = count == package.Length && offset == 0 ? package : package.AsSpan(offset, count).ToArray()
                }, ct).ConfigureAwait(false);
                offset += count;
            }
            var commit = await SendAsync(new()
            {
                Operation = ProjectResourceOperation.CommitUpload, UploadId = begin.UploadId
            }, ct).ConfigureAwait(false);
            return ProjectResourceJson.Decode<ProjectResourceRecord>(commit.Json);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await SendAsync(new() { Operation = ProjectResourceOperation.CancelUpload, UploadId = begin.UploadId }, cleanup.Token).ConfigureAwait(false); }
            catch (Exception ex) { projectFrameCut.Shared.Logger.Log(ex, "Cancel resource upload"); }
            throw;
        }
    }

    public async Task<byte[]> DownloadPackageAsync(string scope, Guid id, string contentHash = "", CancellationToken ct = default)
    {
        using var output = new MemoryStream();
        long offset = 0;
        string hash = contentHash;
        string packageHash = "";
        while (true)
        {
            var response = await SendAsync(new()
            {
                Operation = ProjectResourceOperation.ReadPackage, Scope = scope, Id = id.ToString(),
                ContentHash = contentHash, Offset = offset
            }, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(hash) && !string.Equals(hash, response.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Resource content changed during download.");
            hash = response.ContentHash;
            packageHash = response.PackageHash;
            await output.WriteAsync(response.Content, ct).ConfigureAwait(false);
            offset = response.Offset;
            if (response.Done) break;
        }
        var bytes = output.ToArray();
        if (packageHash.Length > 0)
        {
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, packageHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded resource package failed its hash check.");
        }
        return bytes;
    }

    public async Task<byte[]?> GetPreviewAsync(string scope, Guid id, CancellationToken ct = default)
    {
        try
        {
            return (await SendAsync(new()
            {
                Operation = ProjectResourceOperation.GetPreview, Scope = scope, Id = id.ToString()
            }, ct).ConfigureAwait(false)).Content;
        }
        catch (projectFrameCut.Render.Contracts.RenderRpcException)
        {
            return null;
        }
    }

    public async Task SetPreviewAsync(string scope, Guid id, byte[] png, CancellationToken ct = default)
    {
        _ = await SendAsync(new()
        {
            Operation = ProjectResourceOperation.SetPreview, Scope = scope, Id = id.ToString(), Content = png
        }, ct).ConfigureAwait(false);
    }

    public static byte[] BuildPackage(string kind, int payloadSchema, string name, string description,
        IReadOnlyDictionary<string, byte[]> files)
    {
        if (files.Count == 0) throw new ArgumentException("A resource package needs at least one payload file.", nameof(files));
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var now = DateTimeOffset.UtcNow;
            var manifest = new ProjectResourcePackageManifest
            {
                Kind = kind, PayloadSchema = payloadSchema, Name = name, Description = description
            };
            var resourceManifest = new ProjectResourceManifest
            {
                Id = Guid.NewGuid(), Kind = kind, PayloadSchema = payloadSchema,
                Name = name, Description = description, Origin = "package",
                CreatedAtUtc = now, ModifiedAtUtc = now
            };
            foreach (var (path, content) in files)
            {
                var normalized = NormalizePayloadPath(path);
                var file = new ProjectResourcePackageFile
                {
                    Path = normalized, Length = content.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()
                };
                manifest.Files.Add(file);
                resourceManifest.Files.Add(new()
                {
                    Path = normalized["files/".Length..], Length = file.Length, Sha256 = file.Sha256
                });
                using var entry = archive.CreateEntry(normalized, CompressionLevel.Optimal).Open();
                entry.Write(content);
            }
            using (var manifestEntry = archive.CreateEntry(ProjectResourcePackageManifest.FileName, CompressionLevel.Optimal).Open())
                JsonSerializer.Serialize(manifestEntry, manifest, ProjectResourceJson.Options);
            using (var resourceMarker = archive.CreateEntry(ProjectResourceManifest.FileName, CompressionLevel.Optimal).Open())
                JsonSerializer.Serialize(resourceMarker, resourceManifest, ProjectResourceJson.Options);
        }
        return output.ToArray();
    }

    public static ProjectResourcePackageContent ReadPackage(byte[] package)
    {
        using var input = new MemoryStream(package, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var manifestEntry = archive.GetEntry(ProjectResourcePackageManifest.FileName)
            ?? throw new InvalidDataException("The resource package has no manifest.");
        var markerEntry = archive.GetEntry(ProjectResourceManifest.FileName)
            ?? throw new InvalidDataException("The resource package has no resource.pjfc marker.");
        using (var stream = manifestEntry.Open())
        {
            var manifest = JsonSerializer.Deserialize<ProjectResourcePackageManifest>(stream, ProjectResourceJson.Options)
                ?? throw new InvalidDataException("The resource package manifest is empty.");
            if (manifest.Format != ProjectResourcePackageManifest.FormatVersion)
                throw new InvalidDataException("Unsupported resource package format.");
            if (manifest.Files is null || manifest.Files.Count == 0)
                throw new InvalidDataException("The resource package has no payload files.");
            ProjectResourceManifest marker;
            using (var markerStream = markerEntry.Open())
                marker = JsonSerializer.Deserialize<ProjectResourceManifest>(markerStream, ProjectResourceJson.Options)
                    ?? throw new InvalidDataException("The resource.pjfc marker is empty.");
            if (marker.Format != ProjectResourceManifest.FormatVersion || marker.Id == Guid.Empty
                || !string.Equals(marker.Kind, manifest.Kind, StringComparison.OrdinalIgnoreCase)
                || marker.PayloadSchema != manifest.PayloadSchema || marker.Name != manifest.Name
                || marker.Description != manifest.Description || marker.Files is null
                || marker.Files.Count != manifest.Files.Count)
                throw new InvalidDataException("The resource.pjfc marker does not match the package manifest.");
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var file in manifest.Files)
            {
                var relativePath = file.Path.StartsWith("files/", StringComparison.Ordinal)
                    ? file.Path["files/".Length..] : file.Path;
                var markerFile = marker.Files.FirstOrDefault(item => item.Path == relativePath);
                if (markerFile is null || markerFile.Length != file.Length
                    || !string.Equals(markerFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The resource.pjfc marker does not match: {file.Path}");
                var entry = archive.GetEntry(file.Path) ?? throw new InvalidDataException($"Missing resource file: {file.Path}");
                using var content = new MemoryStream();
                using (var source = entry.Open()) source.CopyTo(content);
                var bytes = content.ToArray();
                if (bytes.Length != file.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Resource file failed validation: {file.Path}");
                // 包内路径统一带 files/ 前缀，对调用方暴露资源内的相对路径
                files[file.Path.StartsWith("files/", StringComparison.Ordinal) ? file.Path["files/".Length..] : file.Path] = bytes;
            }
            return new() { Manifest = manifest, Files = files };
        }
    }

    private static string NormalizePayloadPath(string path)
    {
        var normalized = "files/" + path.Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith('/') || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("The resource payload path is invalid.", nameof(path));
        return normalized;
    }
}
