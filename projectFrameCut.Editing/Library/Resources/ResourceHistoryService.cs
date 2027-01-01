using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ResourceHistoryService : IDisposable
{
    internal const string HistoryDirectoryName = "history";
    internal static readonly Guid OriginNodeId = Guid.Empty;

    private readonly TimeProvider _timeProvider;
    private ResourceHistoryIndexDatabase? _db;
    private string _scope;
    private string _libraryRoot;
    private string _historyRoot;
    private bool _readOnly;

    internal string Scope => _scope;
    internal string LibraryRoot => _libraryRoot;
    internal string HistoryRoot => _historyRoot;
    internal ResourceHistoryIndexDatabase? Database => _db;
    internal bool IsEnabled => _db is not null && !_readOnly;
    internal bool HasDatabase => _db is not null;
    internal Guid CurrentNodeId => _db?.ReadCurrentNodeId() ?? OriginNodeId;

    internal ResourceHistoryService(string scope, string libraryRoot, bool readOnly = false, TimeProvider? timeProvider = null)
    {
        _scope = scope;
        _libraryRoot = Path.GetFullPath(libraryRoot);
        _historyRoot = BuildHistoryRoot(_libraryRoot);
        _readOnly = readOnly;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal static string BuildHistoryRoot(string libraryRoot)
        => Path.Combine(Path.GetFullPath(libraryRoot), "ResourceDatabase", HistoryDirectoryName);

    internal bool TryOpenIfEnabled()
    {
        if (!ResourceHistoryIndexDatabase.IsEnabledOnDisk(_historyRoot))
            return false;
        _db?.Dispose();
        _db = new ResourceHistoryIndexDatabase(_historyRoot, _readOnly);
        return true;
    }

    internal async Task<ResourceHistoryCommitNotification?> EnableAsync(
        List<ResourceHistoryEntry> currentResources,
        long currentRevision,
        CancellationToken ct = default)
    {
        if (_readOnly)
            throw new InvalidOperationException($"Resource history cannot be enabled for read-only scope '{_scope}'.");

        if (_db is not null)
        {
            _db.SetMeta(ResourceHistoryIndexDatabase.MetaEnabled, "true");
            return null;
        }

        var existedAndHadNodes = false;
        Directory.CreateDirectory(_historyRoot);
        _db = new ResourceHistoryIndexDatabase(_historyRoot, readOnly: false);
        _db.SetMeta(ResourceHistoryIndexDatabase.MetaEnabled, "true");
        existedAndHadNodes = _db.GetNodeCount() > 0;

        if (!existedAndHadNodes && currentResources.Count > 0)
        {
            var now = _timeProvider.GetUtcNow();
            var savedAtUtc = now.UtcDateTime;
            var savedAtLocal = now.LocalDateTime;
            foreach (var entry in currentResources)
            {
                if (!entry.External && entry.VersionId == Guid.Empty && !string.IsNullOrEmpty(entry.Directory))
                {
                    entry.VersionId = ResourceHistoryFiles.RegisterLiveDirectory(
                        _db, entry.Id, entry.Kind, entry.ContentHash, entry.Directory, savedAtUtc, savedAtLocal).VersionId;
                }
                if (entry.HasPreview && entry.PreviewVersionId == Guid.Empty && !string.IsNullOrEmpty(entry.Directory))
                {
                    entry.PreviewVersionId = ResourceHistoryFiles.RegisterLivePreview(
                        _db, entry.Id, entry.Kind, entry.ContentHash, $"{entry.Directory.Replace('\\', '/')}/preview.png",
                        savedAtUtc, savedAtLocal).VersionId;
                }
            }
            return await CommitChangeAsync(
                rpcOperation: "ResourceHistory.InitialSnapshot",
                changeReason: "Initial resource library snapshot",
                detail: $"{currentResources.Count} resource(s)",
                paramsSummary: $"{{\"count\":{currentResources.Count}}}",
                resources: currentResources,
                revision: currentRevision,
                extraReferencedVersionIds: null,
                ct: ct).ConfigureAwait(false);
        }

        return null;
    }

    internal void Disable(bool deleteData = false)
    {
        if (_db is not null)
        {
            if (!_readOnly)
            {
                try { _db.SetMeta(ResourceHistoryIndexDatabase.MetaEnabled, "false"); }
                catch (Exception ex) { Logger.Log(ex, $"Disable resource history for scope '{_scope}'"); }
                try { _db.CheckpointWal(); }
                catch (Exception ex) { Logger.Log(ex, $"Checkpoint resource history WAL for scope '{_scope}'"); }
            }
            _db.Dispose();
            _db = null;
        }
        else if (!deleteData && ResourceHistoryIndexDatabase.Exists(_historyRoot) && !_readOnly)
        {
            try
            {
                using var db = new ResourceHistoryIndexDatabase(_historyRoot, readOnly: false);
                db.SetMeta(ResourceHistoryIndexDatabase.MetaEnabled, "false");
                db.CheckpointWal();
            }
            catch (Exception ex) { Logger.Log(ex, $"Mark resource history disabled for scope '{_scope}'"); }
        }

        if (deleteData && Directory.Exists(_historyRoot))
        {
            try { Directory.Delete(_historyRoot, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Delete resource history directory '{_historyRoot}'");
            }
        }
    }

    internal async Task<ResourceHistoryCommitNotification> CommitChangeAsync(
        string rpcOperation,
        string changeReason,
        string detail,
        string paramsSummary,
        List<ResourceHistoryEntry> resources,
        long revision,
        IReadOnlyCollection<Guid>? extraReferencedVersionIds = null,
        CancellationToken ct = default)
    {
        var db = RequireEnabledDb();
        var now = _timeProvider.GetUtcNow();
        var savedAtUtc = now.UtcDateTime;
        var savedAtLocal = now.LocalDateTime;
        var id = Guid.CreateVersion7(now);
        var parentId = db.ReadCurrentNodeId();
        var cloned = resources.Select(r => r.Clone()).ToList();

        var doc = new ResourceHistorySnapshotDocument
        {
            Id = id,
            ParentId = parentId,
            SavedAtUtc = savedAtUtc,
            SavedAtLocal = savedAtLocal,
            ChangeReason = changeReason,
            DetailedChangeReason = detail,
            RpcOperation = rpcOperation,
            RpcParametersSummary = paramsSummary,
            Revision = revision,
            Resources = cloned,
            ResourceCount = cloned.Count
        };

        var relPath = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, ResourceHistoryNodeKinds.Snapshot, id);
        var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(_historyRoot, relPath);
        var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, doc, ProjectPersistenceService.Options).ConfigureAwait(false);

        var refs = ProjectHistoryIndexDatabase.CollectResourceRefs(cloned);
        if (extraReferencedVersionIds is not null)
            refs = refs.Concat(extraReferencedVersionIds).Where(v => v != Guid.Empty).Distinct().ToList();

        var node = new ResourceHistoryIndexNode
        {
            Id = id,
            ParentId = parentId,
            Kind = ResourceHistoryNodeKinds.Snapshot,
            RelativePath = relPath,
            SavedAtUtc = savedAtUtc,
            SavedAtLocal = savedAtLocal,
            ChangeReason = changeReason,
            DetailedChangeReason = detail,
            RpcOperation = rpcOperation,
            RpcParametersSummary = paramsSummary,
            Revision = revision,
            ResourceCount = cloned.Count,
            FileSizeBytes = size,
            Sha256 = sha
        };
        db.InsertNodeAndAdvanceMeta(node, refs, updateCurrentPointer: true);

        return new ResourceHistoryCommitNotification(
            ResourceHistoryNodeId: id,
            ParentResourceHistoryNodeId: parentId,
            Revision: revision,
            SavedAtUtc: savedAtUtc,
            SavedAtLocal: savedAtLocal,
            RpcOperation: rpcOperation,
            ChangeReason: changeReason,
            Detail: detail,
            ParametersSummary: paramsSummary,
            Resources: cloned);
    }

    internal ResourceHistoryState MaterializeState(Guid nodeId)
    {
        if (nodeId == OriginNodeId)
            return new ResourceHistoryState { Resources = [], Revision = 0 };

        var db = _db ?? throw new InvalidOperationException("Resource history database is not open.");
        var node = db.GetNode(nodeId) ?? throw new KeyNotFoundException($"Resource history node '{nodeId}' was not found.");
        var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(_historyRoot, node.RelativePath);
        var doc = ProjectHistoryPatchCodec.ReadJsonVerified<ResourceHistorySnapshotDocument>(abs, node.Sha256, ProjectPersistenceService.Options);
        return new ResourceHistoryState
        {
            Resources = (doc.Resources ?? []).Select(r => r.Clone()).ToList(),
            Revision = doc.Revision
        };
    }

    internal ResourceHistoryState RestoreToNode(Guid nodeId)
    {
        var db = RequireDb();
        var state = MaterializeState(nodeId);
        if (!_readOnly)
        {
            ResourceHistoryFiles.SwitchResourceStateTo(_libraryRoot, _historyRoot, db, state.Resources);
            db.RecordPointer(nodeId);
        }
        return state;
    }

    internal ResourceHistoryState? Undo()
    {
        var db = RequireDb();
        var prev = db.GetPrevious(db.ReadCurrentNodeId());
        if (prev is not { } targetId) return null;
        return RestoreToNode(targetId);
    }

    internal ResourceHistoryState? Redo()
    {
        var db = RequireDb();
        var next = db.GetNext(db.ReadCurrentNodeId());
        if (next == OriginNodeId) return null;
        return RestoreToNode(next);
    }

    internal ResourceHistoryStatus GetStatus()
    {
        if (_db is null)
        {
            return new ResourceHistoryStatus
            {
                Scope = _scope,
                Enabled = false,
                HistoryRoot = _historyRoot,
                CurrentNodeId = OriginNodeId,
                NodeCount = 0,
                CanUndo = false,
                CanRedo = false
            };
        }

        var currentId = _db.ReadCurrentNodeId();
        return new ResourceHistoryStatus
        {
            Scope = _scope,
            Enabled = IsEnabled,
            HistoryRoot = _historyRoot,
            CurrentNodeId = currentId,
            NodeCount = _db.GetNodeCount(),
            CanUndo = _db.GetPrevious(currentId).HasValue,
            CanRedo = _db.GetNext(currentId) != OriginNodeId
        };
    }

    internal ResourceHistoryGraph GetGraph()
    {
        var status = GetStatus();
        if (_db is null)
            return new ResourceHistoryGraph { Status = status, Nodes = [] };

        var all = _db.GetAllNodes();
        var byId = all.ToDictionary(n => n.Id);
        var children = new Dictionary<Guid, List<Guid>> { [OriginNodeId] = [] };
        foreach (var node in all) children[node.Id] = [];
        foreach (var node in all)
        {
            var effectiveParent = node.ParentId != Guid.Empty && byId.ContainsKey(node.ParentId)
                ? node.ParentId
                : OriginNodeId;
            children[effectiveParent].Add(node.Id);
        }

        var nodes = all.Select(n => new ResourceHistoryNodeInfo
        {
            Id = n.Id,
            ParentId = n.ParentId != Guid.Empty && byId.ContainsKey(n.ParentId) ? n.ParentId : OriginNodeId,
            NextIds = children[n.Id],
            Kind = n.Kind,
            SavedAtUtc = n.SavedAtUtc,
            SavedAtLocal = n.SavedAtLocal,
            ChangeReason = n.ChangeReason,
            DetailedChangeReason = n.DetailedChangeReason,
            RpcOperation = n.RpcOperation,
            RpcParametersSummary = n.RpcParametersSummary,
            Revision = n.Revision,
            ResourceCount = n.ResourceCount,
            IsCurrent = n.Id == status.CurrentNodeId
        }).ToList();

        return new ResourceHistoryGraph
        {
            Status = status,
            Nodes = nodes
        };
    }

    internal void DeleteNodesOffline(IEnumerable<Guid> nodeIds)
    {
        var db = RequireEnabledDb();
        var currentId = db.ReadCurrentNodeId();
        var targets = nodeIds.Where(id => id != Guid.Empty && id != currentId).Distinct().ToHashSet();
        if (targets.Count == 0) return;

        var allNodes = db.GetAllNodes().ToDictionary(n => n.Id);
        var childrenByParent = new Dictionary<Guid, List<ResourceHistoryIndexNode>>();
        foreach (var node in allNodes.Values)
        {
            if (!childrenByParent.TryGetValue(node.ParentId, out var list))
                childrenByParent[node.ParentId] = list = [];
            list.Add(node);
        }

        foreach (var targetId in targets)
        {
            if (!allNodes.TryGetValue(targetId, out var target)) continue;
            var newParent = target.ParentId;
            var visited = new HashSet<Guid>();
            while (newParent != Guid.Empty && targets.Contains(newParent) && visited.Add(newParent))
                newParent = allNodes.TryGetValue(newParent, out var p) ? p.ParentId : Guid.Empty;

            if (childrenByParent.TryGetValue(targetId, out var children))
            {
                foreach (var child in children.Where(c => !targets.Contains(c.Id)))
                    db.ReparentNode(child.Id, newParent);
            }

            try
            {
                var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(_historyRoot, target.RelativePath);
                if (File.Exists(abs)) File.Delete(abs);
            }
            catch (Exception ex) { Logger.Log(ex, $"Delete resource history file for {targetId}"); }

            db.DeleteNodeRecord(targetId);
        }

        ResourceHistoryFiles.CollectGarbage(_historyRoot, db);
    }

    internal int CollectGarbage()
    {
        var db = RequireEnabledDb();
        return ResourceHistoryFiles.CollectGarbage(_historyRoot, db);
    }

    internal void ClearHistory(bool disableAfterClear = false)
    {
        if (_readOnly)
            throw new InvalidOperationException($"Resource history cannot be cleared for read-only scope '{_scope}'.");
        Disable(deleteData: true);
        if (!disableAfterClear)
        {
            Directory.CreateDirectory(_historyRoot);
            _db = new ResourceHistoryIndexDatabase(_historyRoot, readOnly: false);
            _db.SetMeta(ResourceHistoryIndexDatabase.MetaEnabled, "true");
        }
    }

    private ResourceHistoryIndexDatabase RequireDb()
        => _db ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{_scope}'.");

    private ResourceHistoryIndexDatabase RequireEnabledDb()
    {
        if (_readOnly)
            throw new InvalidOperationException($"Resource history is read-only for scope '{_scope}'.");
        return _db ?? throw new InvalidOperationException($"Resource history is not enabled for scope '{_scope}'.");
    }

    public void Dispose()
    {
        _db?.Dispose();
        _db = null;
    }
}
