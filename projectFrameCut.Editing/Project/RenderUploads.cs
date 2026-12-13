using System.IO.Compression;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Stages project packages uploaded by clients for remote rendering. Each upload is a single
/// zip archive that is extracted into the project directory of a render session.
/// </summary>
internal sealed class RenderUploads(string root)
{
    public const int ChunkBytes = 8 * 1024 * 1024;
    private const long MaximumBytes = 64L * 1024 * 1024 * 1024;
    private const int MaximumPending = 8;

    private readonly string _root = Path.GetFullPath(root);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Upload> _uploads = [];

    private sealed record Upload(string Path, string Directory, long Length)
    {
        internal DateTime LastActivity { get; set; } = DateTime.UtcNow;
    }

    internal Guid Begin(string name, long length)
    {
        if (length <= 0 || length > MaximumBytes) throw new ArgumentException("The project package length is out of range.");
        lock (_gate)
        {
            foreach (var (expired, upload) in _uploads.Where(pair => pair.Value.LastActivity < DateTime.UtcNow.AddMinutes(-30)).ToArray())
            {
                _uploads.Remove(expired);
                Delete(upload.Directory);
            }
            if (_uploads.Count >= MaximumPending) throw new InvalidOperationException("Too many project uploads are in progress.");
            Guid id = Guid.NewGuid();
            string directory = Path.Combine(_root, id.ToString("N"));
            string path = Path.Combine(directory, "package.zip");
            if (!ProjectCachePaths.IsUnder(path, _root)) throw new UnauthorizedAccessException("Invalid render upload directory.");
            Directory.CreateDirectory(directory);
            using (File.Create(path)) { }
            _uploads.Add(id, new(path, directory, length));
            Logger.Log($"Remote render upload {id:D} started ({length:N0} bytes, name '{name}').");
            return id;
        }
    }

    internal async Task AppendAsync(Guid id, long offset, byte[] content, CancellationToken ct)
    {
        Upload upload;
        lock (_gate) upload = Get(id);
        await using var file = new FileStream(upload.Path, FileMode.Open, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        if (offset != file.Length || content.Length < 1 || content.Length > ChunkBytes || file.Length > upload.Length - content.Length)
            throw new ArgumentException("Invalid project package upload range.");
        file.Position = offset;
        try { await file.WriteAsync(content, ct).ConfigureAwait(false); }
        catch
        {
            file.SetLength(offset);
            throw;
        }
        lock (_gate) upload.LastActivity = DateTime.UtcNow;
    }

    /// <summary>Extracts the completed package and returns its project directory.</summary>
    internal string Extract(Guid id)
    {
        Upload upload;
        lock (_gate) upload = Get(id);
        if (new FileInfo(upload.Path).Length != upload.Length) throw new ArgumentException("The project package upload is incomplete.");
        string project = Path.Combine(upload.Directory, "project");
        if (!ProjectCachePaths.IsUnder(project, _root)) throw new UnauthorizedAccessException("Invalid render upload directory.");
        if (Directory.Exists(project)) Directory.Delete(project, true);
        Directory.CreateDirectory(project);
        try
        {
            ZipFile.ExtractToDirectory(upload.Path, project);
            if (!File.Exists(Path.Combine(project, "project.pjfc")) && !File.Exists(Path.Combine(project, "project.json")))
                throw new InvalidDataException("The uploaded project package does not contain a project.");
            File.Delete(upload.Path);
            lock (_gate) _uploads.Remove(id);
            return project;
        }
        catch
        {
            Delete(project);
            throw;
        }
    }

    internal void Cancel(Guid id)
    {
        Upload? upload = null;
        lock (_gate)
        {
            if (_uploads.Remove(id, out var removed)) upload = removed;
        }
        if (upload is not null) Delete(upload.Directory);
    }

    /// <summary>Drops a package that was extracted but could not be opened.</summary>
    internal void Discard(Guid id)
    {
        string directory = Path.Combine(_root, id.ToString("N"));
        lock (_gate) _uploads.Remove(id);
        Delete(directory);
    }

    private Upload Get(Guid id)
        => _uploads.TryGetValue(id, out var upload) ? upload : throw new KeyNotFoundException("The project upload is unavailable.");

    private static void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean project upload"); }
    }
}
