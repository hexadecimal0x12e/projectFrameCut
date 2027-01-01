using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Owns the directory-backed resource libraries. Every resource is a folder that holds a
/// <c>resource.pjfc</c> manifest next to its payload files; the category folders sit directly under
/// the user data root (global scope) or <c>resources</c> under the project directory (project scope),
/// while <c>ResourceDatabase/index.json</c> under each library root caches the scanned records.
/// </summary>
internal sealed class ProjectResourceService(string? userDataRoot, string? projectRoot)
{
    private const long MaxPackageBytes = 512L * 1024 * 1024;
    private const long MaxExpandedBytes = 1024L * 1024 * 1024;
    private const int MaxFiles = 4096;
    private const int ChunkBytes = 1024 * 1024;
    private const int MaxPreviewBytes = 4 * 1024 * 1024;
    private const int MaxScanDepth = 8;
    private const int MaxScannedDirectories = 5000;
    private const int IndexSchema = 2;
    private const string GlobalScope = "global";
    private const string ProjectScope = "project";
    internal const string ProjectResourcesDirectory = "resources";
    private const string DatabaseDirectory = "ResourceDatabase";
    private const string IndexFileName = "index.json";
    private const string PreviewFileName = "preview.png";

    private readonly string? _globalRoot = NormalizeRoot(userDataRoot);
    private string? _projectRoot = NormalizeRoot(projectRoot);
    private string? _projectResourcesRoot = ToProjectResourcesRoot(projectRoot);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, UploadState> _uploads = [];
    private readonly Dictionary<string, DownloadState> _downloads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _synchronizedScopes = new(StringComparer.Ordinal);
    private ResourceHistoryService? _globalHistory;
    private ResourceHistoryService? _projectHistory;
    private Func<Task>? _flushPendingAsync;
    private Func<ResourceHistoryCommitNotification, Task>? _onProjectHistoryCommittedAsync;
    private bool _projectReadOnly;

    internal ResourceHistoryService? GetHistoryService(string scope) => scope switch
    {
        GlobalScope => _globalHistory,
        ProjectScope => _projectHistory,
        _ => null
    };

    internal bool HasHistoryEnabled(string scope) => GetHistoryService(scope)?.IsEnabled == true;

    internal void BindProject(string? projectRoot, bool readOnly,
        Func<Task>? flushPendingAsync, Func<ResourceHistoryCommitNotification, Task>? onHistoryCommittedAsync)
    {
        _projectHistory?.Dispose();
        _projectHistory = null;
        _projectRoot = NormalizeRoot(projectRoot);
        _projectResourcesRoot = ToProjectResourcesRoot(projectRoot);
        _projectReadOnly = readOnly;
        _flushPendingAsync = flushPendingAsync;
        _onProjectHistoryCommittedAsync = onHistoryCommittedAsync;
        _synchronizedScopes.Remove(ProjectScope);
        if (_projectResourcesRoot is { } resRoot)
        {
            var svc = new ResourceHistoryService(ProjectScope, resRoot, readOnly);
            if (svc.TryOpenIfEnabled())
                _projectHistory = svc;
            else
                svc.Dispose();
        }
    }

    internal async Task<ResourceHistoryStatus> SetHistoryEnabledAsync(string scope, bool enabled, bool deleteData = false, CancellationToken ct = default)
    {
        var root = RequireRoot(scope);
        if (scope == ProjectScope && _projectReadOnly)
            throw new InvalidOperationException("The project resource library is read-only.");

        var current = GetHistoryService(scope);
        if (!enabled)
        {
            if (current is not null)
            {
                current.Disable(deleteData);
                if (scope == GlobalScope) _globalHistory = null;
                else _projectHistory = null;
            }
            else if (deleteData)
            {
                using var temp = new ResourceHistoryService(scope, root, readOnly: false);
                temp.Disable(deleteData: true);
            }
            return new ResourceHistoryStatus
            {
                Scope = scope,
                Enabled = false,
                HistoryRoot = ResourceHistoryService.BuildHistoryRoot(root)
            };
        }

        if (current is { IsEnabled: true })
            return current.GetStatus();

        await EnsureSynchronizedAsync(scope, force: false, ct).ConfigureAwait(false);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var entries = index.Resources.Select(r => r.ToHistoryEntry()).ToList();

        var service = current ?? new ResourceHistoryService(scope, root, readOnly: false);
        var initialCommit = await service.EnableAsync(entries, index.Revision, ct).ConfigureAwait(false);
        if (scope == GlobalScope) _globalHistory = service;
        else _projectHistory = service;

        if (initialCommit is not null)
        {
            for (int i = 0; i < index.Resources.Count && i < entries.Count; i++)
            {
                index.Resources[i].VersionId = entries[i].VersionId;
                index.Resources[i].PreviewVersionId = entries[i].PreviewVersionId;
            }
            await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
            if (scope == ProjectScope && _onProjectHistoryCommittedAsync is not null)
                await _onProjectHistoryCommittedAsync(initialCommit).ConfigureAwait(false);
        }

        return service.GetStatus();
    }

    internal async Task<bool> RestoreProjectHistoryNodeAsync(Guid resourceHistoryNodeId, CancellationToken ct = default)
    {
        if (_projectResourcesRoot is not { } root) return false;
        if (_projectHistory is not { HasDatabase: true } svc) return false;
        if (_projectReadOnly) return false;
        var state = svc.RestoreToNode(resourceHistoryNodeId);
        await ApplyRestoredProjectStateAsync(state.Resources, state.Revision, ct).ConfigureAwait(false);
        return true;
    }

    internal async Task<(List<ResourceHistoryEntry> Resources, long Revision)> CaptureProjectSnapshotAsync(CancellationToken ct = default)
    {
        if (_projectResourcesRoot is not { } root) return ([], 0);
        await EnsureSynchronizedAsync(ProjectScope, force: false, ct).ConfigureAwait(false);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        return (index.Resources.Select(r => r.ToHistoryEntry()).ToList(), index.Revision);
    }

    internal async Task ApplyRestoredProjectStateAsync(List<ResourceHistoryEntry> entries, long revision, CancellationToken ct = default)
    {
        if (_projectResourcesRoot is not { } root) return;
        var index = new LibraryIndex
        {
            SchemaVersion = IndexSchema,
            Revision = revision,
            Resources = entries.Select(IndexEntry.FromHistoryEntry).ToList()
        };
        await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
        _synchronizedScopes.Add(ProjectScope);
    }

    private async Task FlushPendingIfProjectAsync(string scope)
    {
        if (scope == ProjectScope && HasHistoryEnabled(ProjectScope) && _flushPendingAsync is not null)
            await _flushPendingAsync().ConfigureAwait(false);
    }

    private async Task CommitScopeHistoryAsync(string scope, LibraryIndex index, string rpcOperation,
        string changeReason, string detail, string paramsSummary, IReadOnlyCollection<Guid>? extraRefs = null)
    {
        var history = GetHistoryService(scope);
        if (history is not { IsEnabled: true }) return;
        var resources = index.Resources.Select(r => r.ToHistoryEntry()).ToList();
        var commit = await history.CommitChangeAsync(
            rpcOperation, changeReason, detail, paramsSummary, resources, index.Revision, extraRefs).ConfigureAwait(false);
        if (scope == ProjectScope && _onProjectHistoryCommittedAsync is not null)
            await _onProjectHistoryCommittedAsync(commit).ConfigureAwait(false);
    }

    private ResourceHistoryService EnsureGlobalHistoryChecked()
    {
        if (_globalHistory is null && _globalRoot is not null)
        {
            var svc = new ResourceHistoryService(GlobalScope, _globalRoot, readOnly: false);
            if (svc.TryOpenIfEnabled()) _globalHistory = svc;
            else svc.Dispose();
        }
        return _globalHistory ?? new ResourceHistoryService(GlobalScope, RequireRoot(GlobalScope), readOnly: false);
    }

    private ResourceHistoryStatus GetHistoryStatusCore(string scope)
    {
        var root = RequireRoot(scope);
        var svc = scope == GlobalScope && _globalHistory is null
            ? TryOpenReadOnlyOrExisting(scope, root)
            : GetHistoryService(scope);
        if (svc is null)
            return new ResourceHistoryStatus { Scope = scope, Enabled = false, HistoryRoot = ResourceHistoryService.BuildHistoryRoot(root) };
        var status = svc.GetStatus();
        if (!ReferenceEquals(svc, GetHistoryService(scope))) svc.Dispose();
        return status;
    }

    private ResourceHistoryService? TryOpenReadOnlyOrExisting(string scope, string root)
    {
        var svc = new ResourceHistoryService(scope, root, readOnly: scope == ProjectScope && _projectReadOnly);
        if (svc.TryOpenIfEnabled()) return svc;
        svc.Dispose();
        return null;
    }

    private async Task<ResourceHistoryStatus> ApplyScopeHistoryStateAsync(string scope, ResourceHistoryState? restored, CancellationToken ct)
    {
        var root = RequireRoot(scope);
        var svc = GetHistoryService(scope) ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{scope}'.");
        if (restored is not null)
        {
            var index = new LibraryIndex
            {
                SchemaVersion = IndexSchema,
                Revision = restored.Revision,
                Resources = restored.Resources.Select(IndexEntry.FromHistoryEntry).ToList()
            };
            await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
            _synchronizedScopes.Add(scope);
        }
        return svc.GetStatus();
    }

    private Task<ResourceHistoryStatus> HandleSetHistoryEnabledAsync(string scope, SetResourceHistoryEnabledRequest request, CancellationToken ct)
        => SetHistoryEnabledAsync(scope, request.Enabled, request.DeleteData, ct);

    private ResourceHistoryGraph ReadHistoryCore(string scope)
    {
        var root = RequireRoot(scope);
        var svc = GetHistoryService(scope);
        if (svc is not null) return svc.GetGraph();
        using var opened = TryOpenReadOnlyOrExisting(scope, root);
        return opened is not null
            ? opened.GetGraph()
            : new ResourceHistoryGraph
            {
                Status = new ResourceHistoryStatus
                {
                    Scope = scope, Enabled = false, HistoryRoot = ResourceHistoryService.BuildHistoryRoot(root)
                }
            };
    }

    private ResourceHistoryStatus DeleteHistoryNodesCore(string scope, DeleteResourceHistoryNodesRequest request)
    {
        var svc = GetHistoryService(scope) ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{scope}'.");
        svc.DeleteNodesOffline(request.NodeIds);
        return svc.GetStatus();
    }

    private ResourceHistoryStatus ClearHistoryCore(string scope, ClearResourceHistoryRequest request)
    {
        var svc = GetHistoryService(scope) ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{scope}'.");
        svc.ClearHistory(request.DisableAfterClear);
        if (request.DisableAfterClear)
        {
            if (scope == GlobalScope) _globalHistory = null;
            else _projectHistory = null;
        }
        return GetHistoryStatusCore(scope);
    }

    private sealed class LibraryIndex
    {
        public int SchemaVersion { get; set; } = IndexSchema;
        public long Revision { get; set; }
        public List<IndexEntry> Resources { get; set; } = [];
    }

    private sealed class IndexEntry
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = "";
        public int PayloadSchema { get; set; } = 1;
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Origin { get; set; } = "";
        public string ContentHash { get; set; } = "";
        public long Size { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset ModifiedAtUtc { get; set; }
        public bool HasPreview { get; set; }
        /// <summary>Relative folder under the library root; absolute when <see cref="External"/>.</summary>
        public string Directory { get; set; } = "";
        public bool External { get; set; }
        public long ManifestStamp { get; set; }
        public Guid VersionId { get; set; }
        public Guid PreviewVersionId { get; set; }

        public ProjectResourceRecord ToRecord() => new()
        {
            Id = Id, Kind = Kind, PayloadSchema = PayloadSchema, Name = Name, Description = Description,
            ContentHash = ContentHash, Size = Size, CreatedAtUtc = CreatedAtUtc, ModifiedAtUtc = ModifiedAtUtc,
            Origin = Origin, HasPreview = HasPreview
        };

        public ResourceHistoryEntry ToHistoryEntry() => new()
        {
            Id = Id, Kind = Kind, PayloadSchema = PayloadSchema, Name = Name, Description = Description,
            Origin = Origin, ContentHash = ContentHash, Size = Size, CreatedAtUtc = CreatedAtUtc,
            ModifiedAtUtc = ModifiedAtUtc, HasPreview = HasPreview, Directory = Directory,
            External = External, ManifestStamp = ManifestStamp, VersionId = VersionId, PreviewVersionId = PreviewVersionId
        };

        public static IndexEntry FromHistoryEntry(ResourceHistoryEntry entry) => new()
        {
            Id = entry.Id, Kind = entry.Kind, PayloadSchema = entry.PayloadSchema, Name = entry.Name,
            Description = entry.Description, Origin = entry.Origin, ContentHash = entry.ContentHash,
            Size = entry.Size, CreatedAtUtc = entry.CreatedAtUtc, ModifiedAtUtc = entry.ModifiedAtUtc,
            HasPreview = entry.HasPreview, Directory = entry.Directory, External = entry.External,
            ManifestStamp = entry.ManifestStamp, VersionId = entry.VersionId, PreviewVersionId = entry.PreviewVersionId
        };
    }

    private sealed class UploadState
    {
        public required ProjectResourceUpload Metadata { get; init; }
        public required string Root { get; init; }
        public required string Path { get; init; }
        public long Written { get; set; }
    }

    private sealed class DownloadState
    {
        public required byte[] Package { get; init; }
        public required string PackageHash { get; init; }
    }

    private sealed class PackageManifestResult
    {
        public int PayloadSchema { get; init; }
        public List<ProjectResourcePackageFile> Files { get; init; } = [];
    }

    internal async Task<ProjectResourceResponse> HandleAsync(ProjectResourceRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return request.Operation switch
            {
                ProjectResourceOperation.ListLibraries => JsonResponse(await ListLibrariesAsync(ct).ConfigureAwait(false)),
                ProjectResourceOperation.Query => JsonResponse(await QueryAsync(ProjectResourceJson.Decode<ProjectResourceQuery>(request.Json), ct).ConfigureAwait(false)),
                ProjectResourceOperation.Get => JsonResponse(await GetAsync(request.Scope, ParseId(request.Id), ct).ConfigureAwait(false)),
                ProjectResourceOperation.Mutate => JsonResponse(await MutateAsync(request.Scope, ProjectResourceJson.Decode<ProjectResourceMutation>(request.Json), ct).ConfigureAwait(false)),
                ProjectResourceOperation.BeginUpload => await BeginUploadAsync(ProjectResourceJson.Decode<ProjectResourceUpload>(request.Json), ct).ConfigureAwait(false),
                ProjectResourceOperation.AppendUpload => await AppendUploadAsync(request, ct).ConfigureAwait(false),
                ProjectResourceOperation.CommitUpload => await CommitUploadAsync(request.UploadId, ct).ConfigureAwait(false),
                ProjectResourceOperation.CancelUpload => await CancelUploadAsync(request.UploadId, ct).ConfigureAwait(false),
                ProjectResourceOperation.ReadPackage => await ReadPackageAsync(request, ct).ConfigureAwait(false),
                ProjectResourceOperation.GetPreview => await GetPreviewAsync(request.Scope, ParseId(request.Id), ct).ConfigureAwait(false),
                ProjectResourceOperation.SetPreview => await SetPreviewAsync(request.Scope, ParseId(request.Id), request.Content, ct).ConfigureAwait(false),
                ProjectResourceOperation.Scan => JsonResponse(await EnsureSynchronizedAsync(request.Scope, force: true, ct).ConfigureAwait(false)),
                ProjectResourceOperation.RegisterDirectory => JsonResponse(await RegisterDirectoryAsync(
                    request.Scope, ProjectResourceJson.Decode<ProjectResourceDirectoryImport>(request.Json), ct).ConfigureAwait(false)),
                ProjectResourceOperation.GetHistoryStatus => JsonResponse(GetHistoryStatusCore(request.Scope)),
                ProjectResourceOperation.SetHistoryEnabled => JsonResponse(await HandleSetHistoryEnabledAsync(
                    request.Scope, ProjectResourceJson.Decode<SetResourceHistoryEnabledRequest>(request.Json), ct).ConfigureAwait(false)),
                ProjectResourceOperation.ReadHistory => JsonResponse(ReadHistoryCore(request.Scope)),
                ProjectResourceOperation.RestoreHistory => JsonResponse(await ApplyScopeHistoryStateAsync(
                    request.Scope, GetHistoryService(request.Scope)?.RestoreToNode(Guid.TryParse(request.Id, out var restoreId) ? restoreId : Guid.Empty)
                        ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{request.Scope}'."), ct).ConfigureAwait(false)),
                ProjectResourceOperation.UndoHistory => JsonResponse(await ApplyScopeHistoryStateAsync(
                    request.Scope, GetHistoryService(request.Scope)?.Undo()
                        ?? null, ct).ConfigureAwait(false)),
                ProjectResourceOperation.RedoHistory => JsonResponse(await ApplyScopeHistoryStateAsync(
                    request.Scope, GetHistoryService(request.Scope)?.Redo()
                        ?? null, ct).ConfigureAwait(false)),
                ProjectResourceOperation.DeleteHistoryNodes => JsonResponse(DeleteHistoryNodesCore(
                    request.Scope, ProjectResourceJson.Decode<DeleteResourceHistoryNodesRequest>(request.Json))),
                ProjectResourceOperation.ClearHistory => JsonResponse(ClearHistoryCore(
                    request.Scope, ProjectResourceJson.Decode<ClearResourceHistoryRequest>(request.Json))),
                ProjectResourceOperation.CollectHistoryGarbage => JsonResponse(new ResourceHistoryGcResult
                {
                    RemovedEntries = (GetHistoryService(request.Scope) ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{request.Scope}'.")).CollectGarbage()
                }),
                _ => throw new ArgumentException($"Unknown resource operation {request.Operation}.")
            };
        }
        finally { _gate.Release(); }
    }

    private static ProjectResourceResponse JsonResponse<T>(T value) => new()
    {
        Json = ProjectResourceJson.Encode(value), Done = true
    };

    private static Guid ParseId(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id : throw new ArgumentException("A valid resource ID is required.");

    private static string? NormalizeRoot(string? root) => string.IsNullOrWhiteSpace(root)
        ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    internal static string GetProjectResourcesRoot(string projectRoot)
        => Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)), ProjectResourcesDirectory);

    private static string? ToProjectResourcesRoot(string? projectRoot)
        => NormalizeRoot(projectRoot) is { } root ? Path.Combine(root, ProjectResourcesDirectory) : null;

    private string? Root(string scope) => scope switch
    {
        GlobalScope => _globalRoot,
        ProjectScope => _projectResourcesRoot,
        _ => throw new ArgumentException("Unknown resource library scope.")
    };

    private string RequireRoot(string scope) => Root(scope)
        ?? throw new InvalidOperationException("This editing server does not have the requested resource library.");

    private bool CanWrite(string scope) => scope switch
    {
        ProjectScope => _projectResourcesRoot is not null && !_projectReadOnly,
        GlobalScope => _globalRoot is not null,
        _ => false
    };

    private static string DatabasePath(string root) => Path.Combine(root, DatabaseDirectory);
    private static string IndexPath(string root) => Path.Combine(DatabasePath(root), IndexFileName);
    private static string ToNativePath(string path) => path.Replace('/', Path.DirectorySeparatorChar);
    private static string ResolveDirectory(string root, IndexEntry entry)
        => entry.External ? entry.Directory : Path.Combine(root, entry.Directory);

    private async Task<LibraryIndex> ReadIndexAsync(string root, CancellationToken ct)
    {
        var path = IndexPath(root);
        if (!File.Exists(path)) return new();
        try
        {
            var index = JsonSerializer.Deserialize<LibraryIndex>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), ProjectResourceJson.Options)
                ?? throw new InvalidDataException("The resource index is empty.");
            if (index.SchemaVersion != IndexSchema) return new();
            index.Resources ??= [];
            return index;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Logger.Log(ex, "Read resource index");
            return new();
        }
    }

    private async Task SaveIndexAsync(string root, LibraryIndex index, CancellationToken ct)
    {
        var directory = DatabasePath(root);
        Directory.CreateDirectory(directory);
        var path = IndexPath(root);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(index, ProjectResourceJson.Options), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    private static void CheckRevision(LibraryIndex index, long expected)
    {
        if (expected != 0 && expected != index.Revision)
            throw new InvalidOperationException("The resource library changed. Reload it and try again.");
    }

    private static IndexEntry FindEntry(LibraryIndex index, Guid? id)
    {
        if (id is null) throw new ArgumentException("A resource ID is required.");
        return index.Resources.FirstOrDefault(item => item.Id == id)
            ?? throw new KeyNotFoundException("The resource was not found.");
    }

    private async Task<List<ProjectResourceLibraryInfo>> ListLibrariesAsync(CancellationToken ct)
    {
        var result = new List<ProjectResourceLibraryInfo>();
        if (_globalRoot is { } global)
        {
            await EnsureSynchronizedAsync(GlobalScope, force: false, ct).ConfigureAwait(false);
            var index = await ReadIndexAsync(global, ct).ConfigureAwait(false);
            result.Add(new()
            {
                Scope = GlobalScope, Name = "Global", Revision = index.Revision,
                CanWrite = CanWrite(GlobalScope), ReadOnlyReason = CanWrite(GlobalScope) ? "" : "This server has no writable global resource library."
            });
        }
        if (_projectResourcesRoot is { } projectResourcesDirectory)
        {
            await EnsureSynchronizedAsync(ProjectScope, force: false, ct).ConfigureAwait(false);
            var index = await ReadIndexAsync(projectResourcesDirectory, ct).ConfigureAwait(false);
            var (projectId, projectName) = await ReadProjectIdentityAsync(ct).ConfigureAwait(false);
            result.Add(new()
            {
                Scope = ProjectScope, Name = "Current project", Revision = index.Revision,
                CanWrite = CanWrite(ProjectScope), ReadOnlyReason = CanWrite(ProjectScope) ? "" : (_projectReadOnly ? "This project is read-only." : "This server has no writable project resource library."),
                ProjectId = projectId, ProjectName = projectName
            });
        }
        return result;
    }

    private async Task<(Guid? Id, string Name)> ReadProjectIdentityAsync(CancellationToken ct)
    {
        if (_projectRoot is not { } projectDirectory) return (null, "");
        var path = Path.Combine(projectDirectory, "project.pjfc");
        if (!File.Exists(path)) return (null, Path.GetFileName(projectDirectory));
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            var root = document.RootElement;
            Guid? id = root.TryGetProperty("ProjectUniqueId", out var idValue) && idValue.TryGetGuid(out var parsed) && parsed != Guid.Empty ? parsed : null;
            var name = root.TryGetProperty("ProjectName", out var nameValue) ? nameValue.GetString() ?? "" : "";
            return (id, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(projectDirectory) : name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Log(ex, "Read project identity for resource library");
            return (null, Path.GetFileName(projectDirectory));
        }
    }

    private async Task<ProjectResourceRecord> GetAsync(string scope, Guid id, CancellationToken ct)
    {
        var index = await ReadIndexAsync(RequireRoot(scope), ct).ConfigureAwait(false);
        return FindEntry(index, id).ToRecord();
    }

    private async Task<ProjectResourcePage> QueryAsync(ProjectResourceQuery query, CancellationToken ct)
    {
        var root = RequireRoot(query.Scope);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        IEnumerable<IndexEntry> items = index.Resources;
        if (!string.IsNullOrWhiteSpace(query.Kind))
            items = items.Where(item => string.Equals(item.Kind, query.Kind, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            items = items.Where(item => item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Description.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
        items = (query.Sort, query.Descending) switch
        {
            ("modified", true) => items.OrderByDescending(item => item.ModifiedAtUtc),
            ("modified", false) => items.OrderBy(item => item.ModifiedAtUtc),
            ("size", true) => items.OrderByDescending(item => item.Size),
            ("size", false) => items.OrderBy(item => item.Size),
            ("kind", true) => items.OrderByDescending(item => item.Kind, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            ("kind", false) => items.OrderBy(item => item.Kind, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            (_, true) => items.OrderByDescending(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        var all = items.ToList();
        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit, 1, 200);
        return new()
        {
            Items = all.Skip(offset).Take(limit).Select(item => item.ToRecord()).ToList(),
            Total = all.Count, Offset = offset, HasMore = offset + limit < all.Count, Revision = index.Revision
        };
    }

    /// <summary>Scans the fixed category folders once per scope; <paramref name="force"/> re-scans explicitly.</summary>
    private async Task<ProjectResourceScanResult> EnsureSynchronizedAsync(string scope, bool force, CancellationToken ct)
    {
        var root = RequireRoot(scope);
        if (!force && !_synchronizedScopes.Add(scope))
            return new() { Revision = (await ReadIndexAsync(root, ct).ConfigureAwait(false)).Revision };
        return await ScanLibraryAsync(root, ct).ConfigureAwait(false);
    }

    /// <summary>Runs the global scan so legacy template / text style folders are migrated before they are listed.</summary>
    internal Task EnsureGlobalLibraryAsync(CancellationToken ct)
        => _globalRoot is null ? Task.CompletedTask : EnsureSynchronizedAsync(GlobalScope, force: false, ct);

    private async Task<ProjectResourceScanResult> ScanLibraryAsync(string root, CancellationToken ct)
    {
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var result = new ProjectResourceScanResult();
        var seen = new HashSet<Guid>();
        MigrateCategoryDirectories(root);

        async Task ScanCategoryAsync(string categoryDirectory, bool migrateLegacy)
        {
            if (migrateLegacy) await MigrateLegacyFilesAsync(categoryDirectory, result, ct).ConfigureAwait(false);
            foreach (var directory in Directory.EnumerateDirectories(categoryDirectory).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var manifestPath = Path.Combine(directory, ProjectResourceManifest.FileName);
                if (!File.Exists(manifestPath)) continue;
                var relative = Path.GetRelativePath(root, directory);
                var stamp = File.GetLastWriteTimeUtc(manifestPath).Ticks;
                var existing = index.Resources.FirstOrDefault(item => !item.External
                    && string.Equals(item.Directory, relative, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && existing.ManifestStamp == stamp
                    && !string.Equals(existing.Kind, ProjectResourceKinds.Template, StringComparison.OrdinalIgnoreCase))
                {
                    seen.Add(existing.Id);
                    continue;
                }
                try
                {
                    var manifest = await ReadManifestAsync(directory, ct).ConfigureAwait(false);
                    if (string.Equals(manifest.Kind, ProjectResourceKinds.Template, StringComparison.OrdinalIgnoreCase)
                        && ProjectResourceTemplateLayout.NeedsNormalize(directory, manifest))
                    {
                        ProjectResourceTemplateLayout.Normalize(directory, manifest);
                        await WriteManifestAsync(directory, manifest, ct).ConfigureAwait(false);
                        stamp = File.GetLastWriteTimeUtc(manifestPath).Ticks;
                    }
                    var files = VerifyManifestFiles(directory, manifest);
                    Upsert(index, CreateEntry(manifest, files, relative, external: false, stamp, directory), seen, result, relative);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Logger.Log(ex, $"Scan resource directory {directory}");
                    result.Errors.Add($"{relative}: {ex.Message}");
                }
            }
        }

        var known = ProjectResourceKinds.Categories.Select(item => item.Directory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, category) in ProjectResourceKinds.Categories)
        {
            var categoryDirectory = Path.Combine(root, category);
            if (Directory.Exists(categoryDirectory)) await ScanCategoryAsync(categoryDirectory, migrateLegacy: true).ConfigureAwait(false);
        }
        // Registered plugin resource kinds own category folders at the library root.
        foreach (var descriptor in ProjectResourceKindRegistry.Shared.GetAll())
        {
            var category = descriptor.ResolveCategoryDirectory();
            if (!known.Add(category)) continue;
            var categoryDirectory = Path.Combine(root, category);
            if (Directory.Exists(categoryDirectory)) await ScanCategoryAsync(categoryDirectory, migrateLegacy: false).ConfigureAwait(false);
        }
        // Custom kinds keep their own category folder; re-scan the categories the index already knows about.
        var extraCategories = index.Resources
            .Where(item => !item.External)
            .Select(item => Path.GetDirectoryName(item.Directory))
            .Where(directory => !string.IsNullOrEmpty(directory) && !known.Contains(directory!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var category in extraCategories)
        {
            var categoryDirectory = Path.Combine(root, category!);
            if (Directory.Exists(categoryDirectory)) await ScanCategoryAsync(categoryDirectory, migrateLegacy: false).ConfigureAwait(false);
        }
        foreach (var entry in index.Resources.Where(item => item.External).ToList())
            if (Directory.Exists(entry.Directory)) seen.Add(entry.Id);
        result.Removed = index.Resources.RemoveAll(item => !seen.Contains(item.Id));
        if (result.Added > 0 || result.Updated > 0 || result.Removed > 0)
        {
            index.Revision++;
            await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
            if (string.Equals(root, _projectResourcesRoot, StringComparison.OrdinalIgnoreCase) && HasHistoryEnabled(ProjectScope))
            {
                var nowUtc = DateTime.UtcNow;
                var nowLocal = nowUtc.ToLocalTime();
                var db = _projectHistory!.Database!;
                foreach (var entry in index.Resources)
                {
                    if (!entry.External && entry.VersionId == Guid.Empty && !string.IsNullOrEmpty(entry.Directory))
                        entry.VersionId = ResourceHistoryFiles.RegisterLiveDirectory(db, entry.Id, entry.Kind, entry.ContentHash, entry.Directory, nowUtc, nowLocal).VersionId;
                    if (entry.HasPreview && entry.PreviewVersionId == Guid.Empty && !string.IsNullOrEmpty(entry.Directory))
                        entry.PreviewVersionId = ResourceHistoryFiles.RegisterLivePreview(db, entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/{PreviewFileName}", nowUtc, nowLocal).VersionId;
                }
                await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
                await CommitScopeHistoryAsync(ProjectScope, index, "ProjectResources.Scan",
                    "Scan project resources", $"+{result.Added} ~{result.Updated} -{result.Removed}",
                    $"{{\"added\":{result.Added},\"updated\":{result.Updated},\"removed\":{result.Removed}}}").ConfigureAwait(false);
            }
        }
        result.Revision = index.Revision;
        return result;
    }

    /// <summary>Renames category folders created before the "My " prefix to their new names.</summary>
    private static void MigrateCategoryDirectories(string root)
    {
        foreach (var (legacy, current) in ProjectResourceKinds.CategoryRenames)
        {
            var legacyDirectory = Path.Combine(root, legacy);
            if (!Directory.Exists(legacyDirectory)) continue;
            var currentDirectory = Path.Combine(root, current);
            try
            {
                if (!Directory.Exists(currentDirectory))
                {
                    Directory.Move(legacyDirectory, currentDirectory);
                    continue;
                }
                foreach (var entry in Directory.EnumerateFileSystemEntries(legacyDirectory).ToList())
                {
                    var name = Path.GetFileName(entry);
                    var target = Path.Combine(currentDirectory, name);
                    for (int suffix = 2; File.Exists(target) || Directory.Exists(target); suffix++)
                        target = Path.Combine(currentDirectory, $"{name}-{suffix}");
                    if (Directory.Exists(entry)) Directory.Move(entry, target);
                    else File.Move(entry, target);
                }
                if (!Directory.EnumerateFileSystemEntries(legacyDirectory).Any()) Directory.Delete(legacyDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Migrate resource category {legacyDirectory}");
            }
        }
    }

    /// <summary>Moves flat legacy files into per-resource folders.</summary>
    private static async Task MigrateLegacyFilesAsync(string categoryDirectory, ProjectResourceScanResult result, CancellationToken ct)
    {
        var category = Path.GetFileName(categoryDirectory);
        if (category == "My Templates")
        {
            await MigrateFlatTemplateFilesAsync(categoryDirectory, result, ct).ConfigureAwait(false);
            return;
        }
        var extension = category switch
        {
            "My TextStyles" => ".json",
            "My EffectGroups" => ".pjfcEBG",
            _ => null
        };
        if (extension is null) return;
        foreach (var file in Directory.EnumerateFiles(categoryDirectory, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (extension == ".json") await MigrateTextStyleAsync(categoryDirectory, file, result, ct).ConfigureAwait(false);
                else await MigrateEffectGroupAsync(categoryDirectory, file, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                Logger.Log(ex, $"Migrate legacy resource file {file}");
                result.Errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
    }

    /// <summary>Pairs flat template listings and .pjfcTemplate archives into extracted resource folders.</summary>
    private static async Task MigrateFlatTemplateFilesAsync(string categoryDirectory, ProjectResourceScanResult result, CancellationToken ct)
    {
        var listings = new Dictionary<Guid, string>();
        var archives = new Dictionary<Guid, string>();
        foreach (var file in Directory.EnumerateFiles(categoryDirectory, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var extension = Path.GetExtension(file);
            if (extension.Equals(".pjfcTemplate", StringComparison.OrdinalIgnoreCase))
            {
                if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var packageId) && packageId != Guid.Empty)
                    archives[packageId] = file;
                continue;
            }
            if (!extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                if (!json.Contains("template-meta-v2", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(json);
                var id = ReadGuid(document.RootElement, "TemplateId");
                if (id == Guid.Empty) id = ReadGuid(document.RootElement, "TemplateID");
                if (id == Guid.Empty) continue;
                listings[id] = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Logger.Log(ex, $"Read legacy template listing {file}");
                result.Errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
        foreach (var (id, listing) in listings)
        {
            if (!archives.TryGetValue(id, out var archive))
            {
                var target = Path.Combine(categoryDirectory, id.ToString("N"));
                if (File.Exists(Path.Combine(target, ProjectResourceManifest.FileName))
                    && File.Exists(Path.Combine(target, ProjectResourceKinds.TemplateListing)))
                {
                    // 已经迁移过，清理遗留的顶层列表副本
                    File.Delete(listing);
                    continue;
                }
                result.Errors.Add($"{Path.GetFileName(listing)}: 找不到对应的 .pjfcTemplate 包。");
                continue;
            }
            archives.Remove(id);
            try
            {
                await MigrateTemplateAsync(categoryDirectory, id, listing, archive, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                Logger.Log(ex, $"Migrate template resource {id}");
                result.Errors.Add($"{id:N}: {ex.Message}");
            }
        }
        foreach (var (id, archive) in archives)
        {
            try
            {
                await MigrateTemplateAsync(categoryDirectory, id, null, archive, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                Logger.Log(ex, $"Migrate template archive {archive}");
                result.Errors.Add($"{id:N}: {ex.Message}");
            }
        }
    }

    private static async Task MigrateTemplateAsync(string categoryDirectory, Guid id, string? listing, string archive,
        ProjectResourceScanResult result, CancellationToken ct)
    {
        var target = Path.Combine(categoryDirectory, id.ToString("N"));
        if (!await CheckMigrationTargetAsync(target, id, result).ConfigureAwait(false)) return;
        Directory.CreateDirectory(target);
        var listingTarget = Path.Combine(target, ProjectResourceKinds.TemplateListing);
        var extracted = Path.Combine(target, ProjectResourceKinds.TemplateArchiveDirectory);
        var staging = Path.Combine(target, ".extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(archive, staging, overwriteFiles: true);
            // 已有的解压数据不覆盖，移动到 My Templates/existing_extracted_payload 备份
            ProjectResourceTemplateLayout.ReplaceExtractedData(target, staging);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        if (listing is not null) File.Move(listing, listingTarget, overwrite: true);
        File.Delete(archive);
        var name = "";
        try
        {
            if (File.Exists(listingTarget))
                using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(listingTarget, ct).ConfigureAwait(false)))
                    name = ReadString(document.RootElement, "TemplateName");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, $"Read migrated template listing {listingTarget}");
        }
        if (string.IsNullOrWhiteSpace(name)) name = ReadStringFromFile(Path.Combine(extracted, ProjectResourceKinds.TemplateListing), "TemplateName");
        if (!File.Exists(listingTarget))
            await File.WriteAllTextAsync(listingTarget, BuildTemplateListingJson(id, extracted), ct).ConfigureAwait(false);
        var stamp = File.GetLastWriteTimeUtc(extracted);
        var manifest = new ProjectResourceManifest
        {
            Id = id, Kind = ProjectResourceKinds.Template, PayloadSchema = 1,
            Name = string.IsNullOrWhiteSpace(name) ? id.ToString() : name, Description = "从模板库迁移",
            Origin = "legacy:template:" + id.ToString("N"), CreatedAtUtc = stamp, ModifiedAtUtc = stamp
        };
        ProjectResourceTemplateLayout.Normalize(target, manifest);
        await WriteManifestAsync(target, manifest, ct).ConfigureAwait(false);
    }

    private static string BuildTemplateListingJson(Guid id, string extractedDirectory)
    {
        var templateJson = Path.Combine(extractedDirectory, ProjectResourceKinds.TemplateListing);
        var name = ReadStringFromFile(templateJson, "TemplateName");
        var listing = new Dictionary<string, object?>
        {
            ["$schema"] = "template-meta-v2",
            ["TemplateId"] = id,
            ["TemplateName"] = string.IsNullOrWhiteSpace(name) ? id.ToString() : name,
            ["Scope"] = ReadIntFromFile(templateJson, "Scope"),
            ["TemplateVersion"] = ReadIntFromFile(templateJson, "TemplateVersion"),
            ["HaveAsset"] = File.Exists(Path.Combine(extractedDirectory, "metadata.json")) || Directory.Exists(Path.Combine(extractedDirectory, "assets")),
            ["IsScript"] = File.Exists(Path.Combine(extractedDirectory, "script.ps1")),
            ["CreatedInAPIVersion"] = ReadIntFromFile(templateJson, "CreatedInAPIVersion"),
            ["CreatedAt"] = DateTime.Now,
            ["Category"] = "Other",
            ["Description"] = string.IsNullOrWhiteSpace(name) ? id.ToString() : name,
            ["Duration"] = "00:00",
            ["PreviewPath"] = "",
            ["UsageCount"] = 0,
            ["Readme"] = ""
        };
        return JsonSerializer.Serialize(listing, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ReadStringFromFile(string path, string name)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return ReadString(document.RootElement, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Log(ex, $"Read template json {path}");
            return "";
        }
    }

    private static int ReadIntFromFile(string path, string name)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var property in document.RootElement.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value))
                    return value;
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Log(ex, $"Read template json {path}");
            return 0;
        }
    }


    private static async Task MigrateTextStyleAsync(string categoryDirectory, string file, ProjectResourceScanResult result, CancellationToken ct)
    {
        var folderName = Path.GetFileNameWithoutExtension(file);
        if (folderName.Length == 0) return;
        Guid id = Guid.Empty;
        string name = "";
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
            id = ReadGuid(document.RootElement, "Id");
            name = ReadString(document.RootElement, "Name");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, $"Read legacy text style {file}");
        }
        if (id == Guid.Empty) id = Guid.NewGuid();
        var target = Path.Combine(categoryDirectory, folderName);
        if (!await CheckMigrationTargetAsync(target, id, result).ConfigureAwait(false)) return;
        Directory.CreateDirectory(target);
        var payload = Path.Combine(target, ProjectResourceKinds.TextStylePayload);
        File.Move(file, payload, overwrite: true);
        var stamp = File.GetLastWriteTimeUtc(payload);
        var manifest = CreateManifest(id, ProjectResourceKinds.TextStyle, 1,
            string.IsNullOrWhiteSpace(name) ? folderName : name, "从文本样式库迁移",
            "legacy:textStyle:" + id.ToString("N"), stamp, [payload]);
        await WriteManifestAsync(target, manifest, ct).ConfigureAwait(false);
    }

    private static async Task MigrateEffectGroupAsync(string categoryDirectory, string file, ProjectResourceScanResult result, CancellationToken ct)
    {
        var hash = Path.GetFileNameWithoutExtension(file);
        if (hash.Length == 0) return;
        var target = Path.Combine(categoryDirectory, hash);
        var id = DeterministicGuid("projectFrameCut.effectGroup:" + hash.ToLowerInvariant());
        if (!await CheckMigrationTargetAsync(target, id, result).ConfigureAwait(false)) return;
        Directory.CreateDirectory(target);
        var payload = Path.Combine(target, ProjectResourceKinds.EffectGroupPayload);
        File.Move(file, payload, overwrite: true);
        var stamp = File.GetLastWriteTimeUtc(payload);
        var manifest = CreateManifest(id, ProjectResourceKinds.EffectGroup, 1,
            "Effect 组 " + hash[..Math.Min(8, hash.Length)], "从 Effect 组库迁移",
            "legacy:effectGroup:" + hash.ToLowerInvariant(), stamp, [payload]);
        await WriteManifestAsync(target, manifest, ct).ConfigureAwait(false);
    }

    private static async Task<bool> CheckMigrationTargetAsync(string target, Guid id, ProjectResourceScanResult result)
    {
        var manifestPath = Path.Combine(target, ProjectResourceManifest.FileName);
        if (!File.Exists(manifestPath)) return true;
        var existing = await ReadManifestAsync(target, CancellationToken.None).ConfigureAwait(false);
        if (existing.Id == id) return true;
        result.Errors.Add($"{Path.GetFileName(target)}: 目录已被其他资源占用。");
        return false;
    }

    private static ProjectResourceManifest CreateManifest(Guid id, string kind, int payloadSchema, string name,
        string description, string origin, DateTimeOffset stamp, IEnumerable<string> files)
    {
        var manifest = new ProjectResourceManifest
        {
            Id = id, Kind = kind, PayloadSchema = payloadSchema, Name = name, Description = description,
            Origin = origin, CreatedAtUtc = stamp, ModifiedAtUtc = stamp
        };
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            manifest.Files.Add(new()
            {
                Path = Path.GetFileName(file), Length = new FileInfo(file).Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()
            });
        }
        return manifest;
    }

    private static Guid DeterministicGuid(string value)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static string ReadString(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : "";
        return "";
    }

    private static Guid ReadGuid(JsonElement element, string name)
        => Guid.TryParse(ReadString(element, name), out var id) && id != Guid.Empty ? id : Guid.Empty;

    private static IndexEntry CreateEntry(ProjectResourceManifest manifest, List<ProjectResourcePackageFile> files,
        string directory, bool external, long stamp, string absoluteDirectory)
    {
        var now = DateTimeOffset.UtcNow;
        return new()
        {
            Id = manifest.Id, Kind = manifest.Kind, PayloadSchema = manifest.PayloadSchema,
            Name = manifest.Name, Description = manifest.Description, Origin = manifest.Origin,
            ContentHash = ProjectResourceContentHash.Compute(manifest.Kind, manifest.PayloadSchema, files),
            Size = files.Sum(item => item.Length),
            CreatedAtUtc = manifest.CreatedAtUtc == default ? now : manifest.CreatedAtUtc,
            ModifiedAtUtc = manifest.ModifiedAtUtc == default ? now : manifest.ModifiedAtUtc,
            HasPreview = File.Exists(Path.Combine(absoluteDirectory, PreviewFileName)),
            Directory = directory, External = external, ManifestStamp = stamp
        };
    }

    private static bool EntryEquals(IndexEntry left, IndexEntry right)
        => left.Id == right.Id && left.Kind == right.Kind && left.PayloadSchema == right.PayloadSchema
           && left.Name == right.Name && left.Description == right.Description && left.Origin == right.Origin
           && left.ContentHash == right.ContentHash && left.Size == right.Size
           && left.CreatedAtUtc == right.CreatedAtUtc && left.ModifiedAtUtc == right.ModifiedAtUtc
           && left.HasPreview == right.HasPreview && left.External == right.External
           && left.ManifestStamp == right.ManifestStamp
           && string.Equals(left.Directory, right.Directory, StringComparison.OrdinalIgnoreCase);

    private static bool Upsert(LibraryIndex index, IndexEntry entry, HashSet<Guid> seen,
        ProjectResourceScanResult result, string label)
    {
        var existing = index.Resources.FirstOrDefault(item => item.Id == entry.Id);
        if (existing is null)
        {
            index.Resources.Add(entry);
            seen.Add(entry.Id);
            result.Added++;
            return true;
        }
        if (seen.Contains(entry.Id))
        {
            result.Errors.Add($"{label}: 资源标识符 {entry.Id} 重复。");
            return false;
        }
        seen.Add(entry.Id);
        if (EntryEquals(existing, entry)) return false;
        index.Resources[index.Resources.IndexOf(existing)] = entry;
        result.Updated++;
        return true;
    }

    private async Task<ProjectResourceLibraryInfo> MutateAsync(string scope, ProjectResourceMutation mutation, CancellationToken ct)
    {
        var root = RequireRoot(scope);
        await FlushPendingIfProjectAsync(scope).ConfigureAwait(false);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        CheckRevision(index, mutation.ExpectedRevision);
        string changeReason;
        string detail = "";
        string summary = "{}";
        var extraRefs = new List<Guid>();
        switch (mutation.Action)
        {
            case "renameResource":
            {
                var entry = FindEntry(index, mutation.Id);
                var oldName = entry.Name;
                entry.Name = ResourceName(mutation.Name);
                entry.Description = mutation.Description.Trim();
                entry.ModifiedAtUtc = DateTimeOffset.UtcNow;
                if (!entry.External)
                {
                    var directory = ResolveDirectory(root, entry);
                    var manifest = await ReadManifestAsync(directory, ct).ConfigureAwait(false);
                    manifest.Name = entry.Name;
                    manifest.Description = entry.Description;
                    manifest.ModifiedAtUtc = entry.ModifiedAtUtc;
                    await WriteManifestAsync(directory, manifest, ct).ConfigureAwait(false);
                    entry.ManifestStamp = File.GetLastWriteTimeUtc(Path.Combine(directory, ProjectResourceManifest.FileName)).Ticks;
                }
                changeReason = $"Rename resource {entry.Name}";
                detail = $"{oldName} -> {entry.Name}";
                summary = JsonSerializer.Serialize(new { action = mutation.Action, id = entry.Id, oldName, newName = entry.Name }, ProjectResourceJson.Options);
                break;
            }
            case "deleteResource":
            {
                var entry = FindEntry(index, mutation.Id);
                if (!entry.External)
                {
                    var directory = ResolveDirectory(root, entry);
                    if (HasHistoryEnabled(scope))
                    {
                        var history = GetHistoryService(scope)!;
                        var nowUtc = DateTime.UtcNow;
                        var nowLocal = nowUtc.ToLocalTime();
                        var db = history.Database!;
                        if (entry.HasPreview)
                        {
                            var pRec = ResourceHistoryFiles.ArchiveExistingPreview(root, history.HistoryRoot, db,
                                entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/{PreviewFileName}",
                                nowUtc, nowLocal, entry.PreviewVersionId);
                            entry.PreviewVersionId = pRec.VersionId;
                            extraRefs.Add(pRec.VersionId);
                        }
                        var rec = ResourceHistoryFiles.ArchiveExistingDirectory(root, history.HistoryRoot, db,
                            entry.Id, entry.Kind, entry.ContentHash, entry.Directory, nowUtc, nowLocal, entry.VersionId);
                        entry.VersionId = rec.VersionId;
                        extraRefs.Add(rec.VersionId);
                    }
                    else
                    {
                        try
                        {
                            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Logger.Log(ex, "Delete resource directory");
                        }
                    }
                }
                index.Resources.Remove(entry);
                changeReason = $"Delete resource {entry.Name}";
                detail = entry.Id.ToString("D");
                summary = JsonSerializer.Serialize(new { action = mutation.Action, id = entry.Id, name = entry.Name }, ProjectResourceJson.Options);
                break;
            }
            case "duplicateResource":
            {
                var source = FindEntry(index, mutation.Id);
                var sourceDirectory = ResolveDirectory(root, source);
                var manifest = await ReadManifestAsync(sourceDirectory, ct).ConfigureAwait(false);
                var id = Guid.NewGuid();
                var name = ResourceName(string.IsNullOrWhiteSpace(mutation.Name) ? source.Name + " (copy)" : mutation.Name);
                var directory = UniqueResourceDirectory(root, manifest.Kind, name, id);
                CopyManifestFiles(sourceDirectory, directory, manifest);
                var now = DateTimeOffset.UtcNow;
                manifest.Id = id;
                manifest.Name = name;
                manifest.CreatedAtUtc = now;
                manifest.ModifiedAtUtc = now;
                await WriteManifestAsync(directory, manifest, ct).ConfigureAwait(false);
                CopyPreview(sourceDirectory, directory);
                var created = CreateEntry(manifest, VerifyManifestFiles(directory, manifest),
                    Path.GetRelativePath(root, directory), external: false,
                    File.GetLastWriteTimeUtc(Path.Combine(directory, ProjectResourceManifest.FileName)).Ticks, directory);
                if (HasHistoryEnabled(scope))
                {
                    var db = GetHistoryService(scope)!.Database!;
                    var nowUtc = now.UtcDateTime;
                    var nowLocal = nowUtc.ToLocalTime();
                    created.VersionId = ResourceHistoryFiles.RegisterLiveDirectory(db, created.Id, created.Kind, created.ContentHash, created.Directory, nowUtc, nowLocal).VersionId;
                    if (created.HasPreview)
                        created.PreviewVersionId = ResourceHistoryFiles.RegisterLivePreview(db, created.Id, created.Kind, created.ContentHash, $"{created.Directory.Replace('\\', '/')}/{PreviewFileName}", nowUtc, nowLocal).VersionId;
                }
                index.Resources.Add(created);
                changeReason = $"Duplicate resource {name}";
                detail = $"{source.Id:D} -> {id:D}";
                summary = JsonSerializer.Serialize(new { action = mutation.Action, sourceId = source.Id, id, name }, ProjectResourceJson.Options);
                break;
            }
            case "linkFromGlobal":
            {
                if (scope != ProjectScope)
                    throw new InvalidOperationException("Resources can only be linked into the project library.");
                if (!CanWrite(ProjectScope))
                    throw new InvalidOperationException("The project resource library is read-only.");
                if (_globalRoot is not { } globalRoot)
                    throw new InvalidOperationException("This server has no global resource library.");
                await EnsureSynchronizedAsync(GlobalScope, force: false, ct).ConfigureAwait(false);
                var globalIndex = await ReadIndexAsync(globalRoot, ct).ConfigureAwait(false);
                var source = FindEntry(globalIndex, mutation.Id);
                var sourceDirectory = ResolveDirectory(globalRoot, source);
                if (!Directory.Exists(sourceDirectory))
                    throw new DirectoryNotFoundException($"Resource directory was not found: {sourceDirectory}");
                var manifest = await ReadManifestAsync(sourceDirectory, ct).ConfigureAwait(false);
                var files = VerifyManifestFiles(sourceDirectory, manifest);
                var stamp = File.GetLastWriteTimeUtc(Path.Combine(sourceDirectory, ProjectResourceManifest.FileName)).Ticks;
                var linked = CreateEntry(manifest, files, Path.GetFullPath(sourceDirectory), external: true, stamp, sourceDirectory);
                var existingIndex = index.Resources.FindIndex(item => item.Id == linked.Id);
                if (existingIndex >= 0) index.Resources[existingIndex] = linked;
                else index.Resources.Add(linked);
                changeReason = $"Link resource {linked.Name} from global";
                detail = linked.Id.ToString("D");
                summary = JsonSerializer.Serialize(new { action = mutation.Action, id = linked.Id, name = linked.Name, external = true }, ProjectResourceJson.Options);
                break;
            }
            default:
                throw new ArgumentException("Unknown resource library action.");
        }
        index.Revision++;
        await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
        await CommitScopeHistoryAsync(scope, index, $"ProjectResources.Mutate.{mutation.Action}", changeReason, detail, summary, extraRefs).ConfigureAwait(false);
        return InfoFor(scope, index);
    }

    private static ProjectResourceLibraryInfo InfoFor(string scope, LibraryIndex index) => new()
    {
        Scope = scope, Name = scope == GlobalScope ? "Global" : "Current project", Revision = index.Revision,
        CanWrite = true, ProjectName = scope == ProjectScope ? "Current project" : ""
    };

    private static string ResourceName(string value)
    {
        var name = value.Trim();
        return name.Length is > 0 and <= 300 ? name : throw new ArgumentException("Resource names must contain 1 to 300 characters.");
    }

    private static string SafeDirectoryName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var character in value.Trim())
        {
            if (character is '.' or '/' or '\\' || invalid.Contains(character)) continue;
            builder.Append(character);
            if (builder.Length >= 60) break;
        }
        var name = builder.ToString().Trim();
        return name.Length == 0 ? "Resource" : name;
    }

    private static string UniqueResourceDirectory(string root, string kind, string name, Guid id)
    {
        var categoryDirectory = Path.Combine(root, ProjectResourceKinds.CategoryFor(kind));
        Directory.CreateDirectory(categoryDirectory);
        var baseName = SafeDirectoryName(name) + "-" + id.ToString("N")[..8];
        var candidate = Path.Combine(categoryDirectory, baseName);
        for (int suffix = 2; Directory.Exists(candidate); suffix++)
            candidate = Path.Combine(categoryDirectory, baseName + "-" + suffix);
        return candidate;
    }

    private static void CopyManifestFiles(string source, string target, ProjectResourceManifest manifest)
    {
        Directory.CreateDirectory(target);
        foreach (var file in manifest.Files)
        {
            var sourcePath = Path.Combine(source, ToNativePath(file.Path));
            if (!File.Exists(sourcePath)) throw new FileNotFoundException($"The resource file is missing: {file.Path}");
            var destination = Path.Combine(target, ToNativePath(file.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(sourcePath, destination, overwrite: true);
        }
    }

    private static void CopyPreview(string source, string target)
    {
        var path = Path.Combine(source, PreviewFileName);
        if (!File.Exists(path)) return;
        Directory.CreateDirectory(target);
        File.Copy(path, Path.Combine(target, PreviewFileName), overwrite: true);
    }

    private static void ValidateManifest(ProjectResourceManifest manifest)
    {
        if (!string.Equals(manifest.Format, ProjectResourceManifest.FormatVersion, StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported resource manifest format.");
        if (manifest.Id == Guid.Empty) throw new InvalidDataException("The resource manifest has no identifier.");
        if (string.IsNullOrWhiteSpace(manifest.Kind) || manifest.Kind.Length > 200)
            throw new InvalidDataException("The resource manifest has an invalid kind.");
        if (manifest.PayloadSchema <= 0) throw new InvalidDataException("The resource manifest has an invalid payload schema.");
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 300)
            throw new InvalidDataException("The resource manifest has an invalid name.");
        if (manifest.Files is null || manifest.Files.Count is 0 or > MaxFiles)
            throw new InvalidDataException("The resource manifest has no payload files.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (!IsValidRelativePath(file.Path) || !paths.Add(file.Path))
                throw new InvalidDataException($"The resource manifest contains an invalid path: {file.Path}");
            if (file.Length < 0 || file.Sha256.Length != 64 || file.Sha256.Any(character => !char.IsAsciiHexDigit(character)))
                throw new InvalidDataException($"The resource manifest file entry is invalid: {file.Path}");
        }
        var archivePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var archive in manifest.Archives ?? [])
        {
            if (!IsValidRelativePath(archive.Path) || !IsValidRelativePath(archive.Directory))
                throw new InvalidDataException("The resource manifest contains an invalid archive declaration.");
            if (!archivePaths.Add(archive.Path))
                throw new InvalidDataException("The resource manifest contains a duplicate archive declaration.");
            var prefix = archive.Directory + "/";
            if (!manifest.Files.Any(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)))
                throw new InvalidDataException($"The resource archive has no extracted files: {archive.Path}");
            if (paths.Contains(archive.Path))
                throw new InvalidDataException($"The resource archive payload is also stored as a file: {archive.Path}");
        }
    }

    private static bool IsValidRelativePath(string path)
        => path.Length is > 0 and <= 1024 && !path.Contains('\\') && !path.StartsWith('/') && !path.EndsWith('/')
           && path.Split('/').All(part => part is not ("" or "." or ".."));

    private static ProjectResourceManifest ParseManifest(string json)
    {
        ProjectResourceManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectResourceManifest>(json, ProjectResourceJson.Options)
                ?? throw new InvalidDataException("The resource manifest is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The resource manifest is invalid.", ex);
        }
        manifest.Files ??= [];
        manifest.Archives ??= [];
        ValidateManifest(manifest);
        return manifest;
    }

    private static ProjectResourceManifest ReadManifest(string directory)
        => ParseManifest(File.ReadAllText(Path.Combine(directory, ProjectResourceManifest.FileName)));

    private static async Task<ProjectResourceManifest> ReadManifestAsync(string directory, CancellationToken ct)
        => ParseManifest(await File.ReadAllTextAsync(Path.Combine(directory, ProjectResourceManifest.FileName), ct).ConfigureAwait(false));

    private static async Task WriteManifestAsync(string directory, ProjectResourceManifest manifest, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ProjectResourceManifest.FileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(manifest, ProjectResourceJson.Options), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    private static List<ProjectResourcePackageFile> VerifyManifestFiles(string directory, ProjectResourceManifest manifest)
    {
        var files = new List<ProjectResourcePackageFile>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(directory, ToNativePath(file.Path));
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException($"The resource file is missing: {file.Path}");
            if (info.Length != file.Length) throw new InvalidDataException($"The resource file size does not match its manifest: {file.Path}");
            files.Add(new() { Path = file.Path, Length = file.Length, Sha256 = file.Sha256.ToLowerInvariant() });
        }
        return files;
    }

    private async Task<ProjectResourceResponse> BeginUploadAsync(ProjectResourceUpload upload, CancellationToken ct)
    {
        var root = RequireRoot(upload.Scope);
        ValidateHash(upload.ContentHash, allowEmpty: true);
        if (upload.Length <= 0 || upload.Length > MaxPackageBytes) throw new ArgumentException("The resource package is empty or too large.");
        ResourceName(upload.Name);
        if (string.IsNullOrWhiteSpace(upload.Kind) || upload.Kind.Length > 200) throw new ArgumentException("A resource kind is required.");
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        CheckRevision(index, upload.ExpectedRevision);
        if (upload.ReplaceId is { } id) FindEntry(index, id);
        var uploadId = Guid.NewGuid();
        var directory = Path.Combine(DatabasePath(root), ".uploads");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, uploadId.ToString("N") + ".part");
        await File.WriteAllBytesAsync(path, [], ct).ConfigureAwait(false);
        _uploads[uploadId] = new() { Metadata = upload, Root = root, Path = path };
        return new() { UploadId = uploadId, Done = true };
    }

    private async Task<ProjectResourceResponse> AppendUploadAsync(ProjectResourceRequest request, CancellationToken ct)
    {
        if (!_uploads.TryGetValue(request.UploadId, out var upload)) throw new KeyNotFoundException("The upload session was not found.");
        if (request.Offset != upload.Written) throw new InvalidOperationException("The upload offset is not at the end of the received data.");
        if (request.Content.Length > ChunkBytes) throw new ArgumentException("The upload chunk is too large.");
        if (upload.Written + request.Content.Length > upload.Metadata.Length) throw new ArgumentException("The upload exceeds its declared length.");
        await using (var stream = new FileStream(upload.Path, FileMode.Open, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            stream.Position = upload.Written;
            await stream.WriteAsync(request.Content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        upload.Written += request.Content.Length;
        return new() { UploadId = request.UploadId, Offset = upload.Written, Length = upload.Metadata.Length, Done = true };
    }

    private async Task<ProjectResourceResponse> CommitUploadAsync(Guid uploadId, CancellationToken ct)
    {
        if (!_uploads.TryGetValue(uploadId, out var upload)) throw new KeyNotFoundException("The upload session was not found.");
        if (upload.Written != upload.Metadata.Length) throw new InvalidOperationException("The resource package has not been fully uploaded.");
        var scope = upload.Metadata.Scope;
        await FlushPendingIfProjectAsync(scope).ConfigureAwait(false);
        var hash = await HashFileAsync(upload.Path, ct).ConfigureAwait(false);
        if (upload.Metadata.ContentHash.Length > 0 && !string.Equals(hash, upload.Metadata.ContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The uploaded resource package does not match its declared hash.");
        var package = await ValidatePackageAsync(upload.Path, ct).ConfigureAwait(false);
        var index = await ReadIndexAsync(upload.Root, ct).ConfigureAwait(false);
        CheckRevision(index, upload.Metadata.ExpectedRevision);
        var entry = upload.Metadata.ReplaceId is { } replaceId ? FindEntry(index, replaceId) : null;
        if (entry is not null && !string.Equals(entry.Kind, upload.Metadata.Kind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A resource cannot change its kind when its content is replaced.");
        var id = entry?.Id ?? Guid.NewGuid();
        var name = ResourceName(upload.Metadata.Name);
        var description = upload.Metadata.Description.Trim();
        var kind = upload.Metadata.Kind.Trim();
        var now = DateTimeOffset.UtcNow;
        var nowUtc = now.UtcDateTime;
        var nowLocal = nowUtc.ToLocalTime();
        var extraRefs = new List<Guid>();
        var staging = Path.Combine(DatabasePath(upload.Root), ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ExtractPayload(upload.Path, package.Files, staging);
            var manifest = new ProjectResourceManifest
            {
                Id = id, Kind = kind, PayloadSchema = package.PayloadSchema, Name = name, Description = description,
                Origin = upload.Metadata.Origin, CreatedAtUtc = entry?.CreatedAtUtc ?? now, ModifiedAtUtc = now
            };
            manifest.Files.AddRange(package.Files);
            if (string.Equals(kind, ProjectResourceKinds.Template, StringComparison.OrdinalIgnoreCase)
                && ProjectResourceTemplateLayout.NeedsNormalize(staging, manifest))
                ProjectResourceTemplateLayout.Normalize(staging, manifest);
            var contentHash = ProjectResourceContentHash.Compute(kind, manifest.PayloadSchema, manifest.Files);
            bool copiedPreview = false;
            if (entry is not null && string.Equals(entry.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
            {
                var preview = Path.Combine(ResolveDirectory(upload.Root, entry), PreviewFileName);
                if (File.Exists(preview))
                {
                    File.Copy(preview, Path.Combine(staging, PreviewFileName), overwrite: true);
                    copiedPreview = true;
                }
            }
            await WriteManifestAsync(staging, manifest, ct).ConfigureAwait(false);
            var directory = entry is not null && !entry.External && Directory.Exists(ResolveDirectory(upload.Root, entry))
                ? ResolveDirectory(upload.Root, entry)
                : UniqueResourceDirectory(upload.Root, kind, name, id);
            bool recordHistory = HasHistoryEnabled(scope);
            if (entry is not null && !entry.External && Directory.Exists(directory))
            {
                if (recordHistory)
                {
                    var history = GetHistoryService(scope)!;
                    var db = history.Database!;
                    if (entry.HasPreview && !copiedPreview)
                    {
                        var oldPrev = ResourceHistoryFiles.ArchiveExistingPreview(upload.Root, history.HistoryRoot, db,
                            entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/{PreviewFileName}",
                            nowUtc, nowLocal, entry.PreviewVersionId);
                        extraRefs.Add(oldPrev.VersionId);
                    }
                    var oldDir = ResourceHistoryFiles.ArchiveExistingDirectory(upload.Root, history.HistoryRoot, db,
                        entry.Id, entry.Kind, entry.ContentHash, entry.Directory, nowUtc, nowLocal, entry.VersionId);
                    extraRefs.Add(oldDir.VersionId);
                }
                else
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            else if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
            Directory.Move(staging, directory);
            var scanned = CreateEntry(manifest, manifest.Files, Path.GetRelativePath(upload.Root, directory), external: false,
                File.GetLastWriteTimeUtc(Path.Combine(directory, ProjectResourceManifest.FileName)).Ticks, directory);
            if (recordHistory)
            {
                var db = GetHistoryService(scope)!.Database!;
                scanned.VersionId = ResourceHistoryFiles.RegisterLiveDirectory(db, scanned.Id, scanned.Kind, scanned.ContentHash, scanned.Directory, nowUtc, nowLocal).VersionId;
                if (scanned.HasPreview)
                {
                    scanned.PreviewVersionId = copiedPreview && entry?.PreviewVersionId is { } prevVid && prevVid != Guid.Empty
                        ? prevVid
                        : ResourceHistoryFiles.RegisterLivePreview(db, scanned.Id, scanned.Kind, scanned.ContentHash, $"{scanned.Directory.Replace('\\', '/')}/{PreviewFileName}", nowUtc, nowLocal).VersionId;
                }
            }
            if (entry is null) index.Resources.Add(scanned);
            else index.Resources[index.Resources.IndexOf(entry)] = scanned;
            index.Revision++;
            await SaveIndexAsync(upload.Root, index, ct).ConfigureAwait(false);
            await CommitScopeHistoryAsync(scope, index,
                entry is null ? "ProjectResources.Import" : "ProjectResources.Replace",
                entry is null ? $"Import resource {name}" : $"Replace resource {name}",
                $"{kind}:{id:D}",
                JsonSerializer.Serialize(new { id, name, kind, replaced = entry is not null, contentHash = scanned.ContentHash }, ProjectResourceJson.Options),
                extraRefs).ConfigureAwait(false);
            File.Delete(upload.Path);
            _uploads.Remove(uploadId);
            return new()
            {
                Json = ProjectResourceJson.Encode(scanned.ToRecord()), ContentHash = scanned.ContentHash,
                Length = scanned.Size, Done = true
            };
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Delete resource staging directory"); }
            }
        }
    }

    private static void ExtractPayload(string packagePath, List<ProjectResourcePackageFile> files, string staging)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        foreach (var file in files)
        {
            var entry = archive.GetEntry("files/" + file.Path)
                ?? throw new InvalidDataException($"Missing resource file: {file.Path}");
            var destination = Path.Combine(staging, ToNativePath(file.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private async Task<ProjectResourceResponse> CancelUploadAsync(Guid uploadId, CancellationToken ct)
    {
        if (_uploads.Remove(uploadId, out var upload))
        {
            try { File.Delete(upload.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Delete canceled resource upload"); }
        }
        return await Task.FromResult(new ProjectResourceResponse { Done = true }).ConfigureAwait(false);
    }

    private async Task<ProjectResourceResponse> ReadPackageAsync(ProjectResourceRequest request, CancellationToken ct)
    {
        var root = RequireRoot(request.Scope);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var entry = FindEntry(index, ParseId(request.Id));
        var hash = string.IsNullOrEmpty(request.ContentHash) ? entry.ContentHash : request.ContentHash;
        ValidateHash(hash, allowEmpty: false);
        if (hash != entry.ContentHash) throw new InvalidOperationException("The resource content changed. Reload it and try again.");
        var key = request.Scope + ":" + entry.Id.ToString("N");
        if (request.Offset == 0 || !_downloads.TryGetValue(key, out var download))
        {
            var package = BuildPackageBytes(ResolveDirectory(root, entry), entry);
            download = new() { Package = package, PackageHash = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant() };
            _downloads[key] = download;
        }
        long length = download.Package.Length;
        if (request.Offset < 0 || request.Offset > length) throw new ArgumentOutOfRangeException(nameof(request.Offset));
        int count = (int)Math.Min(ChunkBytes, length - request.Offset);
        var buffer = new byte[count];
        Array.Copy(download.Package, request.Offset, buffer, 0, count);
        bool done = request.Offset + count >= length;
        if (done) _downloads.Remove(key);
        return new()
        {
            Content = buffer, ContentHash = entry.ContentHash, PackageHash = download.PackageHash,
            Offset = request.Offset + count, Length = length, Done = done
        };
    }

    private static byte[] BuildPackageBytes(string directory, IndexEntry entry)
    {
        var manifest = ReadManifest(directory);
        var isTemplate = string.Equals(manifest.Kind, ProjectResourceKinds.Template, StringComparison.OrdinalIgnoreCase);
        var archiveDirectories = new HashSet<string>(
            manifest.Archives.Select(archive => archive.Directory), StringComparer.OrdinalIgnoreCase);
        // 模板的解压目录即使清单漏写 archives 也要从包里排除，并在下面重新打包
        if (isTemplate) archiveDirectories.Add(ProjectResourceKinds.TemplateArchiveDirectory);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (archiveDirectories.Any(path => IsUnderArchive(file.Path, path))) continue;
            var path = Path.Combine(directory, ToNativePath(file.Path));
            if (File.Exists(path)) files[file.Path] = File.ReadAllBytes(path);
        }
        foreach (var archive in manifest.Archives)
        {
            var archiveDirectory = Path.Combine(directory, ToNativePath(archive.Directory));
            if (Directory.Exists(archiveDirectory))
                files[archive.Path] = ProjectResourceTemplateLayout.BuildArchiveBytes(archiveDirectory);
            else
            {
                var stored = Path.Combine(directory, ToNativePath(archive.Path));
                if (File.Exists(stored)) files[archive.Path] = File.ReadAllBytes(stored);
            }
        }
        if (isTemplate && !files.ContainsKey(ProjectResourceKinds.TemplatePayload))
        {
            var extracted = Path.Combine(directory, ProjectResourceKinds.TemplateArchiveDirectory);
            if (Directory.Exists(extracted))
                files[ProjectResourceKinds.TemplatePayload] = ProjectResourceTemplateLayout.BuildArchiveBytes(extracted);
            else
            {
                var stored = Path.Combine(directory, ProjectResourceKinds.TemplatePayload);
                if (File.Exists(stored)) files[ProjectResourceKinds.TemplatePayload] = File.ReadAllBytes(stored);
            }
        }
        // 文本样式 / Effect 组 / 插件自定义类型：历史迁移用的是原始文件名，这里映射回标准载荷键
        var canonical = manifest.Kind switch
        {
            ProjectResourceKinds.TextStyle => ProjectResourceKinds.TextStylePayload,
            ProjectResourceKinds.EffectGroup => ProjectResourceKinds.EffectGroupPayload,
            _ => ProjectResourceKindRegistry.Shared.TryGet(manifest.Kind, out var descriptor)
                 && !string.IsNullOrWhiteSpace(descriptor?.CanonicalPayloadPath)
                ? descriptor.CanonicalPayloadPath
                : null
        };
        if (canonical is not null && !files.ContainsKey(canonical) && files.Count == 1)
        {
            var payload = files.Values.First();
            files.Clear();
            files[canonical] = payload;
        }
        return ProjectResourceClient.BuildPackage(manifest.Kind, manifest.PayloadSchema,
            string.IsNullOrWhiteSpace(manifest.Name) ? entry.Name : manifest.Name,
            string.IsNullOrWhiteSpace(manifest.Description) ? entry.Description : manifest.Description, files);
    }

    private static bool IsUnderArchive(string path, string archiveDirectory)
        => path.Equals(archiveDirectory, StringComparison.OrdinalIgnoreCase)
           || path.StartsWith(archiveDirectory + "/", StringComparison.OrdinalIgnoreCase);

    private async Task<ProjectResourceResponse> GetPreviewAsync(string scope, Guid id, CancellationToken ct)
    {
        var root = RequireRoot(scope);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var entry = FindEntry(index, id);
        if (!entry.HasPreview) throw new FileNotFoundException("The resource has no preview.");
        var path = Path.Combine(ResolveDirectory(root, entry), PreviewFileName);
        if (!File.Exists(path)) throw new FileNotFoundException("The resource preview is missing.");
        return new() { Content = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), ContentHash = entry.ContentHash, Done = true };
    }

    private async Task<ProjectResourceResponse> SetPreviewAsync(string scope, Guid id, byte[] content, CancellationToken ct)
    {
        if (content.Length is 0 or > MaxPreviewBytes || content.AsSpan(0, Math.Min(8, content.Length)).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }) == false)
            throw new ArgumentException("Previews must be PNG images no larger than 4 MB.");
        var root = RequireRoot(scope);
        await FlushPendingIfProjectAsync(scope).ConfigureAwait(false);
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var entry = FindEntry(index, id);
        var directory = ResolveDirectory(root, entry);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, PreviewFileName);
        var extraRefs = new List<Guid>();
        bool recordHistory = HasHistoryEnabled(scope) && !entry.External;
        var nowUtc = DateTime.UtcNow;
        var nowLocal = nowUtc.ToLocalTime();
        if (recordHistory && File.Exists(path))
        {
            var history = GetHistoryService(scope)!;
            var archived = ResourceHistoryFiles.ArchiveExistingPreview(root, history.HistoryRoot, history.Database!,
                entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/{PreviewFileName}",
                nowUtc, nowLocal, entry.PreviewVersionId);
            extraRefs.Add(archived.VersionId);
        }
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, content, ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
        entry.HasPreview = true;
        if (recordHistory)
        {
            var live = ResourceHistoryFiles.RegisterLivePreview(GetHistoryService(scope)!.Database!,
                entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/{PreviewFileName}",
                nowUtc, nowLocal);
            entry.PreviewVersionId = live.VersionId;
        }
        await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
        await CommitScopeHistoryAsync(scope, index, "ProjectResources.SetPreview",
            $"Update preview for {entry.Name}", entry.Id.ToString("D"),
            JsonSerializer.Serialize(new { id = entry.Id, bytes = content.Length }, ProjectResourceJson.Options), extraRefs).ConfigureAwait(false);
        return new() { ContentHash = entry.ContentHash, Done = true };
    }

    private async Task<ProjectResourceScanResult> RegisterDirectoryAsync(string scope, ProjectResourceDirectoryImport request, CancellationToken ct)
    {
        var root = RequireRoot(scope);
        await FlushPendingIfProjectAsync(scope).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Path)) throw new ArgumentException("A directory path is required.");
        var path = Path.GetFullPath(request.Path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"找不到资源目录：{path}");
        var directories = new List<string>();
        if (File.Exists(Path.Combine(path, ProjectResourceManifest.FileName))) directories.Add(path);
        else if (request.Recursive) CollectResourceDirectories(path, 1, directories);
        else
            foreach (var child in Directory.EnumerateDirectories(path).OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
                if (File.Exists(Path.Combine(child, ProjectResourceManifest.FileName))) directories.Add(child);
        if (directories.Count == 0) throw new InvalidDataException("目录中没有找到 resource.pjfc。");
        if (directories.Count > MaxScannedDirectories) throw new InvalidDataException("目录中的资源数量过多。");
        var index = await ReadIndexAsync(root, ct).ConfigureAwait(false);
        var result = new ProjectResourceScanResult();
        var seen = new HashSet<Guid>();
        var extraRefs = new List<Guid>();
        var link = string.Equals(request.Mode, "link", StringComparison.OrdinalIgnoreCase);
        bool recordHistory = HasHistoryEnabled(scope);
        var nowUtc = DateTime.UtcNow;
        var nowLocal = nowUtc.ToLocalTime();
        foreach (var directory in directories.OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var manifest = await ReadManifestAsync(directory, ct).ConfigureAwait(false);
                var files = VerifyManifestFiles(directory, manifest);
                if (link)
                {
                    var stamp = File.GetLastWriteTimeUtc(Path.Combine(directory, ProjectResourceManifest.FileName)).Ticks;
                    Upsert(index, CreateEntry(manifest, files, Path.GetFullPath(directory), external: true, stamp, directory),
                        seen, result, manifest.Name);
                }
                else
                {
                    var existing = index.Resources.FirstOrDefault(item => item.Id == manifest.Id);
                    if (recordHistory && existing is not null && !existing.External && Directory.Exists(ResolveDirectory(root, existing)))
                    {
                        var history = GetHistoryService(scope)!;
                        var oldDir = ResourceHistoryFiles.ArchiveExistingDirectory(root, history.HistoryRoot, history.Database!,
                            existing.Id, existing.Kind, existing.ContentHash, existing.Directory, nowUtc, nowLocal, existing.VersionId);
                        extraRefs.Add(oldDir.VersionId);
                    }
                    var imported = await CopyIntoLibraryAsync(root, directory, manifest, files, index, ct).ConfigureAwait(false);
                    if (recordHistory)
                    {
                        var history = GetHistoryService(scope)!;
                        imported.VersionId = ResourceHistoryFiles.RegisterLiveDirectory(history.Database!,
                            imported.Id, imported.Kind, imported.ContentHash, imported.Directory, nowUtc, nowLocal).VersionId;
                        if (imported.HasPreview)
                            imported.PreviewVersionId = ResourceHistoryFiles.RegisterLivePreview(history.Database!,
                                imported.Id, imported.Kind, imported.ContentHash, $"{imported.Directory.Replace('\\', '/')}/{PreviewFileName}", nowUtc, nowLocal).VersionId;
                    }
                    Upsert(index, imported, seen, result, manifest.Name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Logger.Log(ex, $"Register resource directory {directory}");
                result.Errors.Add($"{directory}: {ex.Message}");
            }
        }
        if (result.Added > 0 || result.Updated > 0)
        {
            index.Revision++;
            await SaveIndexAsync(root, index, ct).ConfigureAwait(false);
            await CommitScopeHistoryAsync(scope, index, "ProjectResources.RegisterDirectory",
                $"Register resources ({result.Added} added, {result.Updated} updated)",
                request.Mode,
                JsonSerializer.Serialize(new { mode = request.Mode, added = result.Added, updated = result.Updated }, ProjectResourceJson.Options),
                extraRefs).ConfigureAwait(false);
        }
        result.Revision = index.Revision;
        return result;
    }

    private static async Task<IndexEntry> CopyIntoLibraryAsync(string root, string sourceDirectory, ProjectResourceManifest manifest,
        List<ProjectResourcePackageFile> files, LibraryIndex index, CancellationToken ct)
    {
        var existing = index.Resources.FirstOrDefault(item => item.Id == manifest.Id);
        var target = existing is not null && !existing.External
            ? ResolveDirectory(root, existing)
            : UniqueResourceDirectory(root, manifest.Kind, manifest.Name, manifest.Id);
        var staging = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyManifestFiles(sourceDirectory, staging, manifest);
            if (string.Equals(manifest.Kind, ProjectResourceKinds.Template, StringComparison.OrdinalIgnoreCase)
                && ProjectResourceTemplateLayout.NeedsNormalize(staging, manifest))
            {
                ProjectResourceTemplateLayout.Normalize(staging, manifest);
                files = manifest.Files;
            }
            await WriteManifestAsync(staging, manifest, ct).ConfigureAwait(false);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Delete resource staging directory"); }
            }
        }
        return CreateEntry(manifest, files, Path.GetRelativePath(root, target), external: false,
            File.GetLastWriteTimeUtc(Path.Combine(target, ProjectResourceManifest.FileName)).Ticks, target);
    }

    private static void CollectResourceDirectories(string path, int depth, List<string> directories)
    {
        if (depth > MaxScanDepth || directories.Count >= MaxScannedDirectories) return;
        foreach (var child in Directory.EnumerateDirectories(path).OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(child, ProjectResourceManifest.FileName))) directories.Add(child);
            else CollectResourceDirectories(child, depth + 1, directories);
        }
    }

    private static async Task<PackageManifestResult> ValidatePackageAsync(string path, CancellationToken ct)
    {
        if (!ZipFileOpen(path, out var archive)) throw new InvalidDataException("The resource package is not a valid zip archive.");
        using (archive)
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            ZipArchiveEntry? manifestEntry = null;
            ZipArchiveEntry? markerEntry = null;
            long expanded = 0;
            foreach (var entry in archive!.Entries)
            {
                var name = entry.FullName;
                if (name.Length == 0 || name.Length > 1024 || name.Contains('\\') || name.StartsWith('/') || name.EndsWith('/')
                    || name.Split('/').Any(part => part is "" or "." or "..") || !entries.TryAdd(name, entry))
                    throw new InvalidDataException($"The resource package contains an invalid or duplicate path: {name}");
                if (entry.Length < 0 || entry.Length > MaxExpandedBytes || (expanded += entry.Length) > MaxExpandedBytes)
                    throw new InvalidDataException("The resource package expands beyond the size limit.");
                if (name == ProjectResourcePackageManifest.FileName) manifestEntry = entry;
                else if (name == ProjectResourceManifest.FileName) markerEntry = entry;
                else if (!name.StartsWith("files/", StringComparison.Ordinal))
                    throw new InvalidDataException($"The resource package contains an unexpected entry: {name}");
                if (entries.Count > MaxFiles + 2) throw new InvalidDataException("The resource package contains too many files.");
            }
            if (manifestEntry is null || manifestEntry.Length <= 0 || manifestEntry.Length > 1024 * 1024)
                throw new InvalidDataException("The resource package has no valid manifest.");
            if (markerEntry is null || markerEntry.Length <= 0 || markerEntry.Length > 1024 * 1024)
                throw new InvalidDataException("The resource package has no valid resource.pjfc marker.");
            ProjectResourcePackageManifest manifest;
            await using (var stream = manifestEntry.Open())
            {
                manifest = await JsonSerializer.DeserializeAsync<ProjectResourcePackageManifest>(stream, ProjectResourceJson.Options, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The resource package manifest is empty.");
            }
            if (manifest.Format != ProjectResourcePackageManifest.FormatVersion)
                throw new InvalidDataException("Unsupported resource package format.");
            if (string.IsNullOrWhiteSpace(manifest.Kind) || manifest.Kind.Length > 200 || manifest.PayloadSchema <= 0)
                throw new InvalidDataException("The resource package manifest has an invalid kind or schema.");
            if (manifest.Files is null || manifest.Files.Count == 0 || manifest.Files.Count > MaxFiles)
                throw new InvalidDataException("The resource package has no payload files.");
            ProjectResourceManifest marker;
            await using (var stream = markerEntry.Open())
            {
                marker = await JsonSerializer.DeserializeAsync<ProjectResourceManifest>(stream, ProjectResourceJson.Options, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The resource.pjfc marker is empty.");
            }
            ValidateManifest(marker);
            if (!string.Equals(marker.Kind, manifest.Kind, StringComparison.OrdinalIgnoreCase)
                || marker.PayloadSchema != manifest.PayloadSchema || marker.Name != manifest.Name
                || marker.Description != manifest.Description || marker.Files.Count != manifest.Files.Count)
                throw new InvalidDataException("The resource.pjfc marker does not match the package manifest.");
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var files = new List<ProjectResourcePackageFile>(manifest.Files.Count);
            foreach (var file in manifest.Files)
            {
                if (!declared.Add(file.Path) || !entries.TryGetValue(file.Path, out var entry) || file.Length != entry.Length
                    || file.Sha256.Length != 64)
                    throw new InvalidDataException($"The resource package file declaration does not match: {file.Path}");
                var relativePath = file.Path.StartsWith("files/", StringComparison.Ordinal)
                    ? file.Path["files/".Length..] : file.Path;
                var markerFile = marker.Files.FirstOrDefault(item => item.Path == relativePath);
                if (markerFile is null || markerFile.Length != file.Length
                    || !string.Equals(markerFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The resource.pjfc marker does not match: {file.Path}");
                var hash = await HashEntryAsync(entry, ct).ConfigureAwait(false);
                if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The resource package file hash does not match: {file.Path}");
                files.Add(new()
                {
                    Path = relativePath,
                    Length = entry.Length, Sha256 = hash.ToLowerInvariant()
                });
            }
            if (declared.Count != entries.Count - 2 || entries.Keys.Any(name =>
                name != ProjectResourcePackageManifest.FileName && name != ProjectResourceManifest.FileName && !declared.Contains(name)))
                throw new InvalidDataException("The resource package contains files missing from its manifest.");
            return new() { PayloadSchema = manifest.PayloadSchema, Files = files };
        }
    }

    private static bool ZipFileOpen(string path, out ZipArchive? archive)
    {
        try
        {
            archive = ZipFile.OpenRead(path);
            return true;
        }
        catch (InvalidDataException)
        {
            archive = null;
            return false;
        }
    }

    private static async Task<string> HashEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open();
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static void ValidateHash(string hash, bool allowEmpty)
    {
        if (hash.Length == 0 && allowEmpty) return;
        if (hash.Length != 64 || hash.Any(character => !char.IsAsciiHexDigit(character)))
            throw new ArgumentException("A resource content hash must contain 64 hexadecimal characters.");
    }
}
