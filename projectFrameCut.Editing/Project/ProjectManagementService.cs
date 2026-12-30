using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public sealed class ProjectManagementService(string projectsRoot,
    Func<string, bool, CancellationToken, Task<OpenEditingProjectResponse>>? startLocal = null) : IRpcDispatcher
{
    private readonly string _root = Path.GetFullPath(projectsRoot);

    public ProjectCatalog List(bool local)
    {
        var catalog = new ProjectCatalog();
        if (!Directory.Exists(_root)) return catalog;
        foreach (var path in Directory.EnumerateDirectories(_root))
        {
            if (IsInternal(path) || IsLink(path)) continue;
            var entry = Describe(path, local);
            if (local || !entry.IsBroken) catalog.Projects.Add(entry);
        }
        return catalog;
    }

    public string Resolve(string projectId, bool local = true)
    {
        var catalogId = projectId.Length == 64 && projectId.All(Uri.IsHexDigit) ? projectId : null;
        var uniqueId = Guid.TryParse(projectId, out var parsed) ? parsed : Guid.Empty;
        if (catalogId is null && uniqueId == Guid.Empty)
            throw new ArgumentException("Invalid project identifier.");
        if (Directory.Exists(_root))
            foreach (var path in Directory.EnumerateDirectories(_root))
            {
                if (IsInternal(path) || IsLink(path)) continue;
                if ((catalogId is not null && string.Equals(Id(path), catalogId, StringComparison.OrdinalIgnoreCase))
                    || (uniqueId != Guid.Empty && ReadUniqueId(path) == uniqueId))
                {
                    if (local || !Describe(path, false).IsBroken) return path;
                }
            }
        throw new DirectoryNotFoundException("The project was not found.");
    }

    private static Guid ReadUniqueId(string path)
    {
        try
        {
            var file = MetadataPath(path);
            return File.Exists(file) ? ProjectPersistenceService.Read<ProjectJSONStructure>(file).ProjectUniqueId : Guid.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Guid.Empty;
        }
    }

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        try
        {
            var args = RenderRpcSerializer.Deserialize<ProjectManagementRequest>(request.Payload);
            var operation = (ProjectManagementOperation)request.OperationCode;
            cancellationToken.ThrowIfCancellationRequested();
            return operation switch
            {
                ProjectManagementOperation.ListProjects => Reply(request, List(true)),
                ProjectManagementOperation.ReadProject => Reply(request, Describe(LocalPath(args), true)),
                ProjectManagementOperation.ReadProjectThumbnail => Reply(request, ReadThumbnail(args.ProjectId)),
                ProjectManagementOperation.OpenProjectSession when startLocal is not null =>
                    Reply(request, await startLocal(LocalPath(args), args.ReadOnly, cancellationToken).ConfigureAwait(false)),
                ProjectManagementOperation.ReadRenderSnapshot => Reply(request, ReadRenderSnapshot(LocalPath(args))),
                ProjectManagementOperation.CreateProject => Reply(request, Create(args, cancellationToken)),
                ProjectManagementOperation.ImportProject => Reply(request, Import(args.LocalPath, cancellationToken)),
                ProjectManagementOperation.CloneProject => Reply(request, Clone(Resolve(args.ProjectId), args.Name, cancellationToken)),
                ProjectManagementOperation.RenameProject => Reply(request, Rename(Resolve(args.ProjectId), args.Name)),
                ProjectManagementOperation.DeleteProject => Reply(request, Delete(Resolve(args.ProjectId))),
                ProjectManagementOperation.ExportProject => Reply(request, Export(Resolve(args.ProjectId), args.LocalPath, cancellationToken)),
                _ => Error(request, RenderErrorCode.Unsupported, "Unsupported project management operation.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested ||
                                                (startLocal is not null && request.OperationCode == (int)ProjectManagementOperation.OpenProjectSession))
        { 
            throw; 
        }
        catch (Exception ex)
        {
            if (ex is not (ProjectInUseException or FileNotFoundException or DirectoryNotFoundException or ArgumentException))
                Logger.Log(ex, $"Project management operation {request.OperationCode}");
            return Failure(request, ex);
        }
    }

    public static RenderResponseEnvelope Reply<T>(RenderRequestEnvelope request, T value) => new()
    {
        RequestId = request.RequestId,
        Payload = RenderRpcSerializer.Serialize(value)
    };

    public static RenderResponseEnvelope Error(RenderRequestEnvelope request, RenderErrorCode code, string message) => new()
    {
        RequestId = request.RequestId,
        Error = new RemoteError { Code = code, Message = message }
    };

    public static RenderResponseEnvelope Failure(RenderRequestEnvelope request, Exception ex)
    {
        if (ex is RenderRpcException rpc) return new() { RequestId = request.RequestId, Error = rpc.Error };
        var code = ex switch
        {
            ProjectInUseException => RenderErrorCode.ProjectInUse,
            FileNotFoundException or DirectoryNotFoundException => RenderErrorCode.ProjectNotFound,
            KeyNotFoundException => RenderErrorCode.SessionNotFound,
            UnauthorizedAccessException => RenderErrorCode.Unauthorized,
            ArgumentException or JsonException => RenderErrorCode.InvalidRequest,
            OperationCanceledException => RenderErrorCode.Canceled,
            _ => RenderErrorCode.BackendFailure
        };
        return Error(request, code, ex.Message);
    }

    private string LocalPath(ProjectManagementRequest request) => string.IsNullOrEmpty(request.ProjectId)
        ? ProjectOpenLock.Canonicalize(request.LocalPath) : Resolve(request.ProjectId);

    private static bool IsInternal(string path) => Path.GetFileName(path).StartsWith(".projectFrameCut", StringComparison.InvariantCultureIgnoreCase);
    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static string Id(string path)
    {
        string name = Path.GetFileName(path);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) name = name.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }

    private static string MetadataPath(string root)
    {
        var path = Path.Combine(root, "project.pjfc");
        return File.Exists(path) ? path : Path.Combine(root, "project.json");
    }

    private static ProjectCatalogEntry Describe(string path, bool local)
    {
        var file = MetadataPath(path);
        ProjectJSONStructure? project = null;
        try
        {
            if (File.Exists(file) && (local || !IsLink(file))) project = ProjectPersistenceService.Read<ProjectJSONStructure>(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (MyLoggerExtensions.LoggingDiagnosticInfo) Logger.Log(ex, "Read project metadata");
        }
        return new()
        {
            Id = Id(path),
            Name = project?.ProjectName ?? Path.GetFileName(path),
            LastChanged = project?.LastChanged,
            LocalPath = local ? path : "",
            Thumbnail = local && project is not null ? Path.Combine(path, "cover.png") : "",
            IsBroken = project is null
        };
    }

    private static EditingProjectState ReadRenderSnapshot(string path)
    {
        using var openLock = ProjectOpenLock.Acquire(path);
        var storage = new ProjectPersistenceService(path);
        var project = storage.ReadProject();
        var (draft, assets) = ProjectHistoryStore.ReadForRender(path, project, ProjectPersistenceService.Options);
        return new()
        {
            ProjectRoot = path,
            ProjectJson = ProjectPersistenceService.Encode(project),
            TimelineJson = ProjectPersistenceService.Encode(draft),
            AssetsJson = ProjectPersistenceService.Encode(assets)
        };
    }

    internal ProjectThumbnail ReadThumbnail(string projectId)
    {
        var root = Resolve(projectId, local: false);
        try
        {
            var project = ProjectPersistenceService.Read<ProjectJSONStructure>(MetadataPath(root));
            if (!string.IsNullOrWhiteSpace(project.ThumbPath)
                && ReadThumbnailFile(Path.Combine(root, project.ThumbPath), root) is { } cover) return cover;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        return ReadThumbnailFile(Path.Combine(root, "cover.png"), root) ?? new();
    }

    private static ProjectThumbnail? ReadThumbnailFile(string path, string root)
    {
        path = Path.GetFullPath(path);
        if (!ProjectMaintenanceService.IsProjectFile(root, path)) return null;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 32 * 1024 * 1024) return null;
        return new() { Content = File.ReadAllBytes(path) };
    }

    private string Destination(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Contains('/') || name.Contains('\\') || name.EndsWith('.') || name.EndsWith(' '))
            throw new ArgumentException("Invalid project name.");
        return Path.Combine(_root, name + ".pjfc");
    }

    private ProjectCatalogEntry Create(ProjectManagementRequest args, CancellationToken ct)
    {
        var project = ProjectPersistenceService.Decode<ProjectJSONStructure>(args.ProjectJson);
        var draft = ProjectPersistenceService.Decode<DraftStructureJSON>(args.TimelineJson);
        var assets = ProjectPersistenceService.Decode<List<AssetItem>>(args.AssetsJson);
        project.ProjectName = args.Name;
        if (project.ProjectUniqueId == Guid.Empty) project.ProjectUniqueId = Guid.CreateVersion7();
        return Publish(Destination(string.IsNullOrEmpty(args.LocalPath) ? args.Name : args.LocalPath), stage =>
        {
            foreach (var (relative, source) in args.PackagedFiles)
            {
                var destination = Path.GetFullPath(Path.Combine(stage, relative));
                if (!destination.StartsWith(Path.Combine(stage, "assets") + Path.DirectorySeparatorChar, ProjectOpenLock.PathComparison))
                    throw new ArgumentException("Invalid template asset path.");
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            WriteNewProject(stage, project, draft, assets);
        }, ct);
    }

    internal ProjectCatalogEntry CreateRemote(ProjectManagementRequest args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (args.Width <= 0 || args.Height <= 0 || args.FrameRate == 0)
            throw new ArgumentException("Project dimensions and frame rate must be positive.");

        var now = DateTime.Now;
        var project = new ProjectJSONStructure
        {
            ProjectName = args.Name,
            ProjectUniqueId = Guid.CreateVersion7(),
            RelativeWidth = args.Width,
            RelativeHeight = args.Height,
            TargetFrameRate = args.FrameRate,
            LastChanged = now,
            NormallyExited = true
        };
        return Publish(Destination(args.Name), stage => WriteNewProject(stage, project, new() { SavedAt = now }, []),
            ct, local: false);
    }

    private static void WriteNewProject(string stage, ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets)
    {
        File.WriteAllText(Path.Combine(stage, "project.pjfc"), ProjectPersistenceService.Encode(project));
        File.WriteAllText(Path.Combine(stage, "timeline.json"), ProjectPersistenceService.Encode(draft));
        File.WriteAllText(Path.Combine(stage, "assets.json"), ProjectPersistenceService.Encode(assets));
    }

    private ProjectCatalogEntry Import(string file, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var target = Path.Combine(_root, name);
        if (Directory.Exists(target) || File.Exists(target))
            target = Path.Combine(_root, $"Imported - {name} {Guid.NewGuid():N}");
        return Publish(target, stage =>
        {
            ZipFile.ExtractToDirectory(file, stage);
            _ = ProjectPersistenceService.Read<ProjectJSONStructure>(MetadataPath(stage));
        }, ct);
    }

    private ProjectCatalogEntry Clone(string source, string name, CancellationToken ct)
    {
        var target = Destination(name);
        if (string.Equals(source, target, ProjectOpenLock.PathComparison)) throw new IOException("The project already exists.");
        using var _ = ProjectOpenLock.Acquire(source);
        return Publish(target, stage =>
        {
            Copy(source, stage, ct);
            RewriteProject(stage, source, target, name, true);
        }, ct);
    }

    internal ProjectCatalogEntry RenameRemote(string projectId, string name)
        => Rename(Resolve(projectId), name, local: false);

    internal EmptyResponse DeleteRemote(string projectId) => Delete(Resolve(projectId));

    private ProjectCatalogEntry Rename(string source, string name, bool local = true)
    {
        var target = Destination(name);
        var same = string.Equals(source, target, ProjectOpenLock.PathComparison);
        if (same)
        {
            using var _ = ProjectOpenLock.Acquire(source);
            RewriteProject(source, source, source, name, false);
            return Describe(source, local);
        }
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("The project already exists.");

        // Hold the parent management lock, verify the project is not open, then release its
        // lock before moving the directory. Keeping the project.lock stream open would block
        // the directory rename on Windows, and the target directory does not exist yet so it
        // cannot be locked in advance.
        using var managementLock = ProjectOpenLock.Acquire(Path.GetDirectoryName(source) ?? source, "project-management.lock");
        using (ProjectOpenLock.Acquire(source)) { }
        Directory.Move(source, target);
        try { RewriteProject(target, source, target, name, false); }
        catch
        {
            Directory.Move(target, source);
            throw;
        }
        return Describe(target, local);
    }

    private EmptyResponse Delete(string source)
    { 
        ProjectOpenLock locker, projectLocker;
        try
        {
            locker = ProjectOpenLock.Acquire(Path.GetDirectoryName(source) ?? source, "project-management.lock");
            projectLocker = ProjectOpenLock.Acquire(source);
        }
        catch (ProjectInUseException)
        {
            throw new IOException("Another project management operation is in progress or the project was in use. Please try again later.");
        }
        using (locker)
        {
            try
            {
                projectLocker.Dispose();
                RemoveTree(source);
            }
            catch (IOException ex)
            {
                throw new IOException($"Failed to delete project because of an I/O error {ex.Message}.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new UnauthorizedAccessException($"Failed to delete project because of an access error {ex.Message}.", ex);
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to delete project because of an unexpected error {ex.Message}.", ex);
            }
        }
        return new();
    }

    private static EmptyResponse Export(string source, string path, CancellationToken ct)
    {
        using var _ = ProjectOpenLock.Acquire(source);
        var historyRoot = Path.Combine(source, ProjectHistoryService.HistoryDirectoryName);
        if (ProjectHistoryIndexDatabase.Exists(historyRoot))
        {
            try { new ProjectHistoryIndexDatabase(historyRoot).CheckpointWal(); }
            catch (Exception ex) { Logger.Log(ex, "Checkpoint history sqlite WAL before export"); }
        }
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                AddDirectoryEntries(archive, source, source, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path);
            return new();
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void AddDirectoryEntries(ZipArchive archive, string root, string directory, CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (IsLink(entry) || IsInternal(entry)
                || string.Equals(name, "project.lock", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry))
            {
                AddDirectoryEntries(archive, root, entry, ct);
            }
            else
            {
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                archive.CreateEntryFromFile(entry, relative, CompressionLevel.SmallestSize);
            }
        }
    }

    private ProjectCatalogEntry Publish(string destination, Action<string> write, CancellationToken ct, bool local = true)
    {
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("The project already exists.");

        ProjectOpenLock locker;
        try
        {
            locker = ProjectOpenLock.Acquire(Path.GetDirectoryName(destination) ?? destination, "project-management.lock");
        }
        catch (ProjectInUseException)
        {
            throw new IOException("Another project management operation is in progress. Please try again later.");
        }

        using (locker)
        {
            try
            {
                Directory.CreateDirectory(destination);
                using (ProjectOpenLock.Acquire(destination))
                {
                    write(destination);
                    ct.ThrowIfCancellationRequested();
                    return Describe(destination, local);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (IOException ex)
            {
                throw new IOException($"Failed to create project directory because of an I/O error {ex.Message}.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new UnauthorizedAccessException($"Failed to create project directory because of an access error {ex.Message}.", ex);
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to create project directory because of an unexpected error {ex.Message}.", ex);
            }
        }

    }

    private static void Copy(string source, string target, CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLink(entry) || IsInternal(entry)
                || string.Equals(Path.GetFileName(entry), "project.lock", StringComparison.OrdinalIgnoreCase)) continue;
            var destination = Path.Combine(target, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                Directory.CreateDirectory(destination);
                Copy(entry, destination, ct);
            }
            else File.Copy(entry, destination);
        }
    }

    private static void RemoveTree(string path)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(entry);
                else File.Delete(entry);
            }
            else if (attributes.HasFlag(FileAttributes.Directory)) RemoveTree(entry);
            else
            {
                if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        var directoryAttributes = File.GetAttributes(path);
        if (directoryAttributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, directoryAttributes & ~FileAttributes.ReadOnly);
        Directory.Delete(path);
    }

    private static void RewriteProject(string directory, string source, string target, string name, bool clone)
    {
        var metadata = MetadataPath(directory);
        var project = JsonNode.Parse(File.ReadAllText(metadata))?.AsObject() ?? throw new InvalidDataException("Invalid project metadata.");
        project[nameof(ProjectJSONStructure.ProjectName)] = name;
        if (clone) project[nameof(ProjectJSONStructure.ProjectUniqueId)] = Guid.CreateVersion7();
        List<(string Path, string Original, JsonNode Value)> changes = [];
        foreach (var path in ProjectDocuments(directory, metadata))
        {
            var original = File.ReadAllText(path);
            JsonNode? document;
            try { document = path == metadata ? project : JsonNode.Parse(original); }
            catch (JsonException ex)
            {
                Logger.Log(ex, $"Read project references in {path}");
                continue;
            }
            if (document is null) continue;
            if (Rebase(document) || path == metadata) changes.Add((path, original, document));
        }
        var written = new List<(string Path, string Original)>();
        var writtenManifests = new List<(string ManifestPath, byte[] OriginalBytes)>();
        var slotsRoot = Path.Combine(directory, "saveSlots");
        var rebasedSlots = false;
        try
        {
            foreach (var change in changes)
            {
                ProjectPersistenceService.WriteAsync(change.Path, change.Value).GetAwaiter().GetResult();
                written.Add((change.Path, change.Original));
            }
            writtenManifests = ProjectSnapshotStore.RebaseSlots(slotsRoot, ProjectPersistenceService.Options, Rebase, out rebasedSlots);
        }
        catch
        {
            foreach (var manifest in writtenManifests) File.WriteAllBytes(manifest.ManifestPath, manifest.OriginalBytes);
            foreach (var change in written) File.WriteAllText(change.Path, change.Original);
            throw;
        }
        if (rebasedSlots)
            ProjectSnapshotStore.CollectGarbage(slotsRoot, ProjectPersistenceService.Options);

        // Update SHA-256 and byte length in history/index.sqlite for any rebased history JSON files.
        var historyRoot = Path.Combine(directory, ProjectHistoryService.HistoryDirectoryName);
        if (ProjectHistoryIndexDatabase.Exists(historyRoot))
        {
            var db = new ProjectHistoryIndexDatabase(historyRoot);
            foreach (var change in written)
            {
                if (!change.Path.StartsWith(historyRoot + Path.DirectorySeparatorChar, ProjectOpenLock.PathComparison)) continue;
                var fileName = Path.GetFileNameWithoutExtension(change.Path);
                Guid id = Guid.Empty;
                if (fileName.StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase))
                    Guid.TryParse(fileName["snapshot_".Length..], out id);
                else if (fileName.StartsWith("patch_", StringComparison.OrdinalIgnoreCase))
                    Guid.TryParse(fileName["patch_".Length..], out id);
                if (id == Guid.Empty) continue;
                var bytes = File.ReadAllBytes(change.Path);
                db.UpdateNodeFileHash(id, bytes.LongLength, ProjectHistoryPatchCodec.ComputeSha256(bytes));
            }
            db.CheckpointWal();
        }

        bool Rebase(JsonNode document)
        {
            var changed = false;
            if (document is JsonObject obj)
            {
                foreach (var (key, value) in obj.ToArray())
                {
                    if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                        key.Contains("path", StringComparison.OrdinalIgnoreCase) && text.StartsWith(source + Path.DirectorySeparatorChar, ProjectOpenLock.PathComparison))
                    {
                        obj[key] = target + text[source.Length..];
                        changed = true;
                    }
                    else if (value is JsonObject or JsonArray) changed |= Rebase(value);
                }
            }
            else if (document is JsonArray array)
                foreach (var node in array)
                    if (node is JsonObject or JsonArray) changed |= Rebase(node);
            return changed;
        }
    }

    private static IEnumerable<string> ProjectDocuments(string directory, string metadata)
    {
        yield return metadata;
        var slots = Path.Combine(directory, "saveSlots");
        var paths = Directory.Exists(slots) && !IsLink(slots)
            ? Directory.EnumerateDirectories(slots, "slot_*").Where(p => !IsLink(p)).Prepend(directory) : [directory];
        foreach (var path in paths)
            foreach (var name in new[] { "timeline.json", "assets.json" })
            {
                var file = Path.Combine(path, name);
                if (File.Exists(file) && !IsLink(file)) yield return file;
            }
        var history = Path.Combine(directory, ProjectHistoryService.HistoryDirectoryName);
        if (Directory.Exists(history) && !IsLink(history))
        {
            foreach (var file in Directory.EnumerateFiles(history, "*.json", SearchOption.AllDirectories))
            {
                if (IsLink(file) || ProjectHistoryIndexDatabase.IsUnderFilesDirectory(history, file)) continue;
                var name = Path.GetFileName(file);
                if (name.StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("patch_", StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }
        }
    }
}
