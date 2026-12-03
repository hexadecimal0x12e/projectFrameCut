using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class AssetUploads
{
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Dictionary<Guid, Upload> _uploads = [];

    private sealed record Upload(string Path, long Length, string Owner)
    {
        internal DateTime LastActivity { get; set; } = DateTime.UtcNow;
    }

    internal Guid Begin(string root, string name, long length, string owner, Guid sessionId = default)
    {
        if (length <= 0) throw new ArgumentException("The upload must provide a positive length.");
        foreach (var (expired, upload) in _uploads.Where(a => a.Value.LastActivity < DateTime.UtcNow.AddMinutes(-30)).ToArray())
            Remove(expired, upload.Owner);
        if (_uploads.Count >= 8) throw new InvalidOperationException("Too many asset uploads are in progress.");
        var folder = Path.Combine(root, ".projectFrameCut-uploads", (sessionId == Guid.Empty ? _instanceId : sessionId).ToString("N"));
        Guid id = Guid.NewGuid();
        string path = Path.Combine(folder, id.ToString("N") + AssetLibraryService.SafeExtension(name));
        if (!ProjectMaintenanceService.IsProjectFile(root, path)) throw new UnauthorizedAccessException("Invalid upload directory.");
        Directory.CreateDirectory(folder);
        using (File.Create(path)) { }
        _uploads.Add(id, new(path, length, owner));
        return id;
    }

    internal async Task AppendAsync(AssetLibraryRequest request, string owner, CancellationToken ct)
        => await AppendAsync(request.UploadId, request.Offset, request.Content, AssetLibraryRequest.ChunkBytes, owner, ct).ConfigureAwait(false);

    internal async Task AppendAsync(Guid id, long offset, byte[] content, int maxBytes, string owner, CancellationToken ct)
    {
        var upload = Get(id, owner);
        await using var file = new FileStream(upload.Path, FileMode.Open, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        if (offset != file.Length || content.Length < 1 || content.Length > maxBytes || file.Length > upload.Length - content.Length)
            throw new ArgumentException("Invalid asset upload range.");
        file.Position = offset;
        try { await file.WriteAsync(content, ct).ConfigureAwait(false); }
        catch { file.SetLength(offset); throw; }
        upload.LastActivity = DateTime.UtcNow;
    }

    internal string CompletedPath(Guid id, string owner)
    {
        var upload = Get(id, owner);
        if (new FileInfo(upload.Path).Length != upload.Length) throw new ArgumentException("The asset upload is incomplete.");
        return upload.Path;
    }

    private Upload Get(Guid id, string owner)
        => _uploads.TryGetValue(id, out var upload) && upload.Owner == owner
            ? upload : throw new KeyNotFoundException("The asset upload is unavailable.");

    internal void Remove(Guid id, string owner)
    {
        if (_uploads.TryGetValue(id, out var upload) && upload.Owner == owner)
        {
            _uploads.Remove(id);
            Delete(upload.Path);
        }
    }

    internal void Clear()
    {
        foreach (var upload in _uploads.Values) Delete(upload.Path);
        _uploads.Clear();
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
            var folder = Path.GetDirectoryName(path)!;
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean asset upload"); }
    }
}
