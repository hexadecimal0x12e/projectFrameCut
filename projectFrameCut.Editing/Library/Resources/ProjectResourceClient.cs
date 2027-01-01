using System.Security.Cryptography;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Editing;

/// <summary>Typed access to one editing connection's global and current-project libraries.</summary>
public sealed class ProjectResourceClient(EditingClient editing) : IProjectResourceClient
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

    /// <summary>Links a resource from the server's global library into the current project library without copying files.</summary>
    public Task<ProjectResourceLibraryInfo> LinkFromGlobalAsync(Guid id, long expectedRevision = 0, CancellationToken ct = default)
        => MutateAsync("project", new()
        {
            Action = "linkFromGlobal",
            Id = id,
            ExpectedRevision = expectedRevision
        }, ct);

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

    public async Task<ResourceHistoryStatus> GetHistoryStatusAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.GetHistoryStatus, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> SetHistoryEnabledAsync(string scope, bool enabled, bool deleteData = false, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.SetHistoryEnabled, Scope = scope,
            Json = ProjectResourceJson.Encode(new SetResourceHistoryEnabledRequest { Enabled = enabled, DeleteData = deleteData })
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryGraph> ReadHistoryAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryGraph>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.ReadHistory, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> RestoreHistoryAsync(string scope, Guid nodeId, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.RestoreHistory, Scope = scope, Id = nodeId.ToString("D")
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> UndoHistoryAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.UndoHistory, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> RedoHistoryAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.RedoHistory, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> DeleteHistoryNodesAsync(string scope, IReadOnlyCollection<Guid> nodeIds, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.DeleteHistoryNodes, Scope = scope,
            Json = ProjectResourceJson.Encode(new DeleteResourceHistoryNodesRequest { NodeIds = [.. nodeIds] })
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryStatus> ClearHistoryAsync(string scope, bool disableAfterClear = false, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryStatus>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.ClearHistory, Scope = scope,
            Json = ProjectResourceJson.Encode(new ClearResourceHistoryRequest { DisableAfterClear = disableAfterClear })
        }, ct).ConfigureAwait(false)).Json);

    public async Task<ResourceHistoryGcResult> CollectHistoryGarbageAsync(string scope, CancellationToken ct = default)
        => ProjectResourceJson.Decode<ResourceHistoryGcResult>((await SendAsync(new()
        {
            Operation = ProjectResourceOperation.CollectHistoryGarbage, Scope = scope
        }, ct).ConfigureAwait(false)).Json);

    public static byte[] BuildPackage(string kind, int payloadSchema, string name, string description,
        IReadOnlyDictionary<string, byte[]> files)
        => ProjectResourcePackageIO.BuildPackage(kind, payloadSchema, name, description, files);

    public static ProjectResourcePackageContent ReadPackage(byte[] package)
        => ProjectResourcePackageIO.ReadPackage(package);
}
