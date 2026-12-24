namespace projectFrameCut.Render.RenderAPIBase.Resources;

/// <summary>
/// Public contract for interacting with the host's global and current-project resource libraries.
/// </summary>
public interface IProjectResourceClient
{
    Task<List<ProjectResourceLibraryInfo>> ListLibrariesAsync(CancellationToken ct = default);
    Task<ProjectResourcePage> QueryAsync(ProjectResourceQuery query, CancellationToken ct = default);
    Task<ProjectResourceRecord> GetAsync(string scope, Guid id, CancellationToken ct = default);
    Task<ProjectResourceLibraryInfo> MutateAsync(string scope, ProjectResourceMutation mutation, CancellationToken ct = default);
    Task<ProjectResourceScanResult> ScanAsync(string scope, CancellationToken ct = default);
    Task<ProjectResourceScanResult> RegisterDirectoryAsync(string scope, string path, string mode = "copy", bool recursive = true, CancellationToken ct = default);
    Task<ProjectResourceRecord> UploadAsync(ProjectResourceUpload upload, byte[] package, CancellationToken ct = default);
    Task<byte[]> DownloadPackageAsync(string scope, Guid id, string contentHash = "", CancellationToken ct = default);
    Task<byte[]?> GetPreviewAsync(string scope, Guid id, CancellationToken ct = default);
    Task SetPreviewAsync(string scope, Guid id, byte[] png, CancellationToken ct = default);
}
