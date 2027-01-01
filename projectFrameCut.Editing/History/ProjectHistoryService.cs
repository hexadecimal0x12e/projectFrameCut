using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ProjectHistoryService
{
    internal const string HistoryDirectoryName = "history";
    internal static readonly Guid OriginSnapshotId = Guid.Empty;
    public const int FullSnapshotPatchThreshold = 100;
    public static readonly TimeSpan FullSnapshotTimeThreshold = TimeSpan.FromHours(2);
    public const int DefaultMemorySnapshotCacheCapacity = 10;
    public const int MaxMemorySnapshotCacheCapacity = 200;
    private const int MaxBidirectionalPatchDistance = 50;

    private readonly ProjectPersistenceService _storage;
    private readonly TimeProvider _timeProvider;
    private ProjectHistoryIndexDatabase? _db;
    private readonly LinkedList<Guid> _cacheOrder = new();
    private readonly Dictionary<Guid, (LinkedListNode<Guid> Node, HistoryMaterializedState State)> _memoryCache = new();
    private int _memoryCacheCapacity = DefaultMemorySnapshotCacheCapacity;

    internal string HistoryRoot => _storage.HistoryRoot;
    internal ProjectHistoryIndexDatabase? Database => _db;
    internal bool HasDatabase => _db is not null;
    internal int MemoryCacheCapacity => _memoryCacheCapacity;
    internal int MemoryCacheCount => _memoryCache.Count;
    internal long MemoryCacheHits { get; private set; }
    internal long MemoryCacheMisses { get; private set; }

    internal ProjectHistoryService(ProjectPersistenceService storage, TimeProvider? timeProvider = null, int? initialCacheCapacity = null)
    {
        _storage = storage;
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (initialCacheCapacity is { } cap)
            SetMemoryCacheCapacity(cap);
    }

    internal void OpenOrCreate(bool readOnly = false, Guid preferredCurrentId = default)
    {
        _db?.Dispose();
        _db = ProjectHistoryIndexDatabase.TryOpenOrRecover(HistoryRoot, readOnly, preferredCurrentId, out _);
    }

    internal void SetMemoryCacheCapacity(int capacity)
    {
        if (capacity < 0 || capacity > MaxMemorySnapshotCacheCapacity)
            throw new ArgumentOutOfRangeException(nameof(capacity), $"History memory cache capacity must be between 0 and {MaxMemorySnapshotCacheCapacity}.");
        _memoryCacheCapacity = capacity;
        TrimMemoryCache();
    }

    internal void ClearMemoryCache()
    {
        _memoryCache.Clear();
        _cacheOrder.Clear();
    }

    internal void ReleaseDatabase()
    {
        _db?.Dispose();
        _db = null;
    }

    internal void CacheState(Guid nodeId, HistoryMaterializedState state)
    {
        if (nodeId == Guid.Empty || _memoryCacheCapacity <= 0) return;
        var clone = state.DeepClone();
        if (_memoryCache.TryGetValue(nodeId, out var existing))
        {
            _cacheOrder.Remove(existing.Node);
            _cacheOrder.AddLast(existing.Node);
            _memoryCache[nodeId] = (existing.Node, clone);
            return;
        }
        var listNode = _cacheOrder.AddLast(nodeId);
        _memoryCache[nodeId] = (listNode, clone);
        TrimMemoryCache();
    }

    private bool TryGetCachedState(Guid nodeId, out HistoryMaterializedState? state)
    {
        if (_memoryCacheCapacity > 0 && _memoryCache.TryGetValue(nodeId, out var entry))
        {
            _cacheOrder.Remove(entry.Node);
            _cacheOrder.AddLast(entry.Node);
            MemoryCacheHits++;
            state = entry.State.DeepClone();
            return true;
        }
        MemoryCacheMisses++;
        state = null;
        return false;
    }

    private void TrimMemoryCache()
    {
        while (_cacheOrder.Count > _memoryCacheCapacity && _cacheOrder.First is { } oldest)
        {
            _cacheOrder.RemoveFirst();
            _memoryCache.Remove(oldest.Value);
        }
    }

    private ProjectHistoryIndexDatabase RequireDb()
    {
        if (_db is null) OpenOrCreate(readOnly: false);
        return _db!;
    }

    internal static bool IsOrigin(Guid id) => id == OriginSnapshotId;
    internal bool Exists(Guid id) => _db is not null && (id == OriginSnapshotId || _db.GetNode(id) is not null);
    internal HistoryIndexNode? GetNode(Guid id) => _db?.GetNode(id);
    internal IEnumerable<Guid> NewestFirst => _db?.GetAllNodes().Select(n => n.Id) ?? [];
    internal Guid? Previous(Guid id) => _db?.GetPrevious(id);
    internal Guid Next(Guid id) => _db?.GetNext(id) ?? Guid.Empty;
    internal List<HistoryPointerRecord> ReadPointers(int limit = 16) => _db?.ReadPointers(limit) ?? [];

    internal HistoryMaterializedState CreateOriginState(HistoryMaterializedState? currentState = null, ProjectJSONStructure? projectOverride = null)
    {
        HistoryProjectMetadata? projectMeta = null;
        if (currentState?.Project is not null)
        {
            projectMeta = currentState.Project;
        }
        else if (projectOverride is not null)
        {
            projectMeta = HistoryProjectMetadata.Capture(projectOverride);
        }
        else
        {
            try
            {
                if (File.Exists(_storage.ProjectPath) || File.Exists(Path.Combine(_storage.Root, "project.json")))
                    projectMeta = HistoryProjectMetadata.Capture(_storage.ReadProject());
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Read project metadata for virtual origin snapshot under '{_storage.Root}'");
            }
        }
        return HistoryMaterializedState.CreateOrigin(projectMeta);
    }

    internal HistoryPointerRecord RecordPointer(Guid nodeId, bool isDirty)
        => RequireDb().RecordPointer(nodeId, isDirty);

    internal string? DetermineSnapshotReason(Guid parentId, DateTime nowUtc, bool forceFullSnapshot, string reasonOverride)
    {
        var db = RequireDb();
        if (parentId == Guid.Empty)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Initial : reasonOverride;
        var parentNode = db.GetNode(parentId);
        if (parentNode is null || parentNode.BaseSnapshotId == Guid.Empty || db.GetNode(parentNode.BaseSnapshotId) is null)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Initial : reasonOverride;
        if (parentNode.Kind == HistoryNodeKinds.Mapping)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Explicit : reasonOverride;
        if (forceFullSnapshot)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Explicit : reasonOverride;
        if (db.GetChildrenCount(parentId) > 0)
            return HistorySnapshotReasons.BranchDivergence;
        var (_, _, lastSnapshotAtUtc, patchesSinceSnapshot, _) = db.ReadStateMeta();
        if (patchesSinceSnapshot >= FullSnapshotPatchThreshold - 1)
            return HistorySnapshotReasons.PeriodicCount;
        if (lastSnapshotAtUtc == default || (nowUtc - lastSnapshotAtUtc) >= FullSnapshotTimeThreshold)
            return HistorySnapshotReasons.PeriodicTime;
        return null;
    }

    internal async Task<HistoryIndexNode?> CommitChangeAsync(
        Guid parentId,
        HistoryMaterializedState afterState,
        HistoryCommitMetadata metadata,
        bool isDirty,
        Guid requestedId = default,
        HistoryMaterializedState? beforeStateOverride = null,
        IReadOnlyCollection<Guid>? additionalResourceVersionRefs = null,
        bool skipIfNoDiff = true,
        bool updateCurrentPointer = true)
    {
        var db = RequireDb();
        var nowOffset = _timeProvider.GetUtcNow();
        var savedAtUtc = nowOffset.UtcDateTime;
        var savedAtLocal = nowOffset.LocalDateTime;
        var id = requestedId == Guid.Empty ? Guid.CreateVersion7(nowOffset) : requestedId;

        HistoryMaterializedState? beforeState = beforeStateOverride;
        if (beforeState is null && parentId != Guid.Empty && db.GetNode(parentId) is not null)
        {
            try { beforeState = MaterializeState(parentId, currentId: Guid.Empty, currentState: null); }
            catch (Exception ex) { Logger.Log(ex, $"Materialize parent history node {parentId} before diff"); }
        }

        HistoryPatchBuildResult? patchResult = null;
        if (beforeState is not null)
        {
            patchResult = ProjectHistoryPatchCodec.BuildPatch(beforeState, afterState);
            if (!patchResult.HasChanges && skipIfNoDiff && !metadata.ForceFullSnapshot)
                return null;
        }

        var requiresFullSnapshot = metadata.ForceFullSnapshot || patchResult is { CanPatch: false };
        var reasonOverride = !string.IsNullOrEmpty(metadata.SnapshotReasonOverride)
            ? metadata.SnapshotReasonOverride
            : (patchResult is { CanPatch: false } ? HistorySnapshotReasons.NonPatchable : string.Empty);
        var snapshotReason = DetermineSnapshotReason(parentId, savedAtUtc, requiresFullSnapshot, reasonOverride);
        var options = ProjectPersistenceService.Options;
        var stateCopy = afterState.DeepClone();
        stateCopy.Timeline.SnapshotID = id;
        stateCopy.Timeline.PreviousSnapshot = parentId;
        stateCopy.Timeline.SavedAt = savedAtLocal;
        stateCopy.Timeline.ChangeReason = metadata.ChangeReason;
        stateCopy.Timeline.DetailedChangeReason = metadata.DetailedChangeReason;
        stateCopy.Timeline.Operator = metadata.Operator;
        stateCopy.Timeline.OperatorDetailName = metadata.OperatorDetailName;
        stateCopy.Timeline.ChangedByUser = metadata.ChangedByUser;
        stateCopy.Timeline.ChangedByUserDisplayName = metadata.ChangedByUserDisplayName;
        stateCopy.Timeline.ProjectSettings = HistoryProjectMetadata.CloneSettings(stateCopy.Project.Settings);

        HistoryIndexNode node;
        List<Guid> resourceRefs;
        if (snapshotReason is not null)
        {
            var doc = new HistorySnapshotDocument
            {
                Id = id,
                ParentId = parentId,
                SavedAtUtc = savedAtUtc,
                SavedAtLocal = savedAtLocal,
                ChangeReason = metadata.ChangeReason,
                DetailedChangeReason = metadata.DetailedChangeReason,
                Operator = metadata.Operator,
                OperatorDetailName = metadata.OperatorDetailName,
                ChangedByUser = metadata.ChangedByUser,
                ChangedByUserDisplayName = metadata.ChangedByUserDisplayName,
                RpcDomain = metadata.RpcDomain,
                RpcOperation = metadata.RpcOperation,
                SnapshotReason = snapshotReason,
                Project = stateCopy.Project,
                Timeline = stateCopy.Timeline,
                Assets = stateCopy.Assets,
                Resources = stateCopy.Resources,
                ResourceRevision = stateCopy.ResourceRevision,
                ClipCount = stateCopy.Timeline.Clips?.Length ?? 0,
                SoundtrackCount = stateCopy.Timeline.SoundTracks?.Length ?? 0,
                AssetCount = stateCopy.Assets.Count,
                ResourceCount = stateCopy.Resources.Count,
                Duration = stateCopy.Timeline.Duration,
                AudioDuration = stateCopy.Timeline.AudioDuration
            };
            var relPath = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, HistoryNodeKinds.Snapshot, id);
            var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, relPath);
            var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, doc, options).ConfigureAwait(false);
            resourceRefs = ProjectHistoryIndexDatabase.CollectResourceRefs(stateCopy.Resources);
            if (additionalResourceVersionRefs is not null)
                resourceRefs = resourceRefs.Concat(additionalResourceVersionRefs).Where(v => v != Guid.Empty).Distinct().ToList();
            node = new HistoryIndexNode
            {
                Id = id, ParentId = parentId, Kind = HistoryNodeKinds.Snapshot, BaseSnapshotId = id,
                RelativePath = relPath, SavedAtUtc = savedAtUtc, SavedAtLocal = savedAtLocal,
                ChangeReason = metadata.ChangeReason, DetailedChangeReason = metadata.DetailedChangeReason,
                Operator = metadata.Operator, OperatorDetailName = metadata.OperatorDetailName,
                ChangedByUser = metadata.ChangedByUser, ChangedByUserName = metadata.ChangedByUserDisplayName,
                RpcDomain = metadata.RpcDomain, RpcOperation = metadata.RpcOperation, SnapshotReason = snapshotReason,
                ClipCount = doc.ClipCount, SoundtrackCount = doc.SoundtrackCount,
                AssetCount = doc.AssetCount, ResourceCount = doc.ResourceCount,
                Duration = doc.Duration, AudioDuration = doc.AudioDuration,
                FileSizeBytes = size, Sha256 = sha
            };
            db.InsertNodeAndAdvanceMeta(node, resourceRefs, isDirty, resetSnapshotCounters: true, updateCurrentPointer: updateCurrentPointer);
        }
        else
        {
            var parentNode = db.GetNode(parentId)!;
            var baseSnapshotId = parentNode.Kind == HistoryNodeKinds.Snapshot ? parentNode.Id : parentNode.BaseSnapshotId;
            var forward = patchResult?.Forward ?? [];
            var beforeValues = patchResult?.BeforeValues;
            var patchDoc = new HistoryPatchDocument
            {
                Id = id,
                ParentId = parentId,
                BaseSnapshotId = baseSnapshotId,
                SavedAtUtc = savedAtUtc,
                SavedAtLocal = savedAtLocal,
                ChangeReason = metadata.ChangeReason,
                DetailedChangeReason = metadata.DetailedChangeReason,
                Operator = metadata.Operator,
                OperatorDetailName = metadata.OperatorDetailName,
                ChangedByUser = metadata.ChangedByUser,
                ChangedByUserDisplayName = metadata.ChangedByUserDisplayName,
                RpcDomain = metadata.RpcDomain,
                RpcOperation = metadata.RpcOperation,
                RpcParametersSummary = metadata.RpcParametersSummary,
                Forward = forward,
                BeforeValues = beforeValues,
                ClipCount = stateCopy.Timeline.Clips?.Length ?? 0,
                SoundtrackCount = stateCopy.Timeline.SoundTracks?.Length ?? 0,
                AssetCount = stateCopy.Assets.Count,
                ResourceCount = stateCopy.Resources.Count,
                Duration = stateCopy.Timeline.Duration,
                AudioDuration = stateCopy.Timeline.AudioDuration
            };
            var relPath = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, HistoryNodeKinds.Patch, id);
            var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, relPath);
            var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, patchDoc, options).ConfigureAwait(false);
            resourceRefs = ProjectHistoryPatchCodec.CollectResourceRefs(forward, beforeValues);
            if (additionalResourceVersionRefs is not null)
                resourceRefs = resourceRefs.Concat(additionalResourceVersionRefs).Where(v => v != Guid.Empty).Distinct().ToList();
            node = new HistoryIndexNode
            {
                Id = id, ParentId = parentId, Kind = HistoryNodeKinds.Patch, BaseSnapshotId = baseSnapshotId,
                RelativePath = relPath, SavedAtUtc = savedAtUtc, SavedAtLocal = savedAtLocal,
                ChangeReason = metadata.ChangeReason, DetailedChangeReason = metadata.DetailedChangeReason,
                Operator = metadata.Operator, OperatorDetailName = metadata.OperatorDetailName,
                ChangedByUser = metadata.ChangedByUser, ChangedByUserName = metadata.ChangedByUserDisplayName,
                RpcDomain = metadata.RpcDomain, RpcOperation = metadata.RpcOperation, SnapshotReason = string.Empty,
                ClipCount = patchDoc.ClipCount, SoundtrackCount = patchDoc.SoundtrackCount,
                AssetCount = patchDoc.AssetCount, ResourceCount = patchDoc.ResourceCount,
                Duration = patchDoc.Duration, AudioDuration = patchDoc.AudioDuration,
                FileSizeBytes = size, Sha256 = sha
            };
            db.InsertNodeAndAdvanceMeta(node, resourceRefs, isDirty, resetSnapshotCounters: false, updateCurrentPointer: updateCurrentPointer);
        }

        CacheState(id, stateCopy);
        return node;
    }

    internal async Task<HistoryIndexNode> CommitMappingSnapshotAsync(
        Guid parentId,
        Guid projectNodeId,
        Guid resourceHistoryNodeId,
        HistoryMaterializedState currentState,
        HistoryCommitMetadata metadata,
        bool isDirty,
        bool updateCurrentPointer = true)
    {
        var db = RequireDb();
        var nowOffset = _timeProvider.GetUtcNow();
        var savedAtUtc = nowOffset.UtcDateTime;
        var savedAtLocal = nowOffset.LocalDateTime;
        var id = Guid.CreateVersion7(nowOffset);

        var effectiveProjectNodeId = projectNodeId != Guid.Empty && db.GetNode(projectNodeId) is not null
            ? projectNodeId
            : ResolveUnderlyingProjectNodeId(db, parentId);
        var baseSnapshotId = ResolveBaseSnapshotId(db, effectiveProjectNodeId);

        var stateCopy = currentState.DeepClone();
        var doc = new HistoryMappingSnapshotDocument
        {
            Id = id,
            ParentId = parentId,
            BaseSnapshotId = baseSnapshotId,
            ProjectNodeId = effectiveProjectNodeId,
            ResourceHistoryNodeId = resourceHistoryNodeId,
            ResourceRevision = stateCopy.ResourceRevision,
            SavedAtUtc = savedAtUtc,
            SavedAtLocal = savedAtLocal,
            ChangeReason = metadata.ChangeReason,
            DetailedChangeReason = metadata.DetailedChangeReason,
            Operator = metadata.Operator,
            OperatorDetailName = metadata.OperatorDetailName,
            ChangedByUser = metadata.ChangedByUser,
            ChangedByUserDisplayName = metadata.ChangedByUserDisplayName,
            RpcDomain = string.IsNullOrEmpty(metadata.RpcDomain) ? HistoryDomains.Resource : metadata.RpcDomain,
            RpcOperation = metadata.RpcOperation,
            RpcParametersSummary = metadata.RpcParametersSummary,
            ClipCount = stateCopy.Timeline.Clips?.Length ?? 0,
            SoundtrackCount = stateCopy.Timeline.SoundTracks?.Length ?? 0,
            AssetCount = stateCopy.Assets.Count,
            ResourceCount = stateCopy.Resources.Count,
            Duration = stateCopy.Timeline.Duration,
            AudioDuration = stateCopy.Timeline.AudioDuration
        };

        var relPath = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, HistoryNodeKinds.Mapping, id);
        var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, relPath);
        var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, doc, ProjectPersistenceService.Options).ConfigureAwait(false);

        var node = new HistoryIndexNode
        {
            Id = id,
            ParentId = parentId,
            Kind = HistoryNodeKinds.Mapping,
            BaseSnapshotId = baseSnapshotId,
            ProjectNodeId = effectiveProjectNodeId,
            ResourceHistoryNodeId = resourceHistoryNodeId,
            RelativePath = relPath,
            SavedAtUtc = savedAtUtc,
            SavedAtLocal = savedAtLocal,
            ChangeReason = metadata.ChangeReason,
            DetailedChangeReason = metadata.DetailedChangeReason,
            Operator = metadata.Operator,
            OperatorDetailName = metadata.OperatorDetailName,
            ChangedByUser = metadata.ChangedByUser,
            ChangedByUserName = metadata.ChangedByUserDisplayName,
            RpcDomain = doc.RpcDomain,
            RpcOperation = metadata.RpcOperation,
            SnapshotReason = HistorySnapshotReasons.Explicit,
            ClipCount = doc.ClipCount,
            SoundtrackCount = doc.SoundtrackCount,
            AssetCount = doc.AssetCount,
            ResourceCount = doc.ResourceCount,
            Duration = doc.Duration,
            AudioDuration = doc.AudioDuration,
            FileSizeBytes = size,
            Sha256 = sha
        };

        db.InsertNodeAndAdvanceMeta(node, referencedVersionIds: null, isDirty: isDirty, resetSnapshotCounters: false, updateCurrentPointer: updateCurrentPointer);
        ApplyNodeMetadata(node, stateCopy);
        CacheState(id, stateCopy);
        return node;
    }

    internal Guid? ResolveResourceHistoryNodeId(Guid nodeId)
    {
        if (_db is null || nodeId == Guid.Empty) return null;
        var cursor = nodeId;
        var visited = new HashSet<Guid>();
        while (cursor != Guid.Empty && visited.Add(cursor))
        {
            var node = _db.GetNode(cursor);
            if (node is null) break;
            if (node.Kind == HistoryNodeKinds.Mapping)
                return node.ResourceHistoryNodeId;
            cursor = node.ParentId;
        }
        return null;
    }

    private static Guid ResolveUnderlyingProjectNodeId(ProjectHistoryIndexDatabase db, Guid nodeId)
    {
        var cursor = nodeId;
        var visited = new HashSet<Guid>();
        while (cursor != Guid.Empty && visited.Add(cursor))
        {
            var node = db.GetNode(cursor);
            if (node is null) break;
            if (node.Kind != HistoryNodeKinds.Mapping)
                return node.Id;
            cursor = node.ProjectNodeId != Guid.Empty ? node.ProjectNodeId : node.ParentId;
        }
        return Guid.Empty;
    }

    private static Guid ResolveBaseSnapshotId(ProjectHistoryIndexDatabase db, Guid nodeId)
    {
        var cursor = nodeId;
        var visited = new HashSet<Guid>();
        while (cursor != Guid.Empty && visited.Add(cursor))
        {
            var node = db.GetNode(cursor);
            if (node is null) break;
            if (node.Kind == HistoryNodeKinds.Snapshot) return node.Id;
            if (node.BaseSnapshotId != Guid.Empty && db.GetNode(node.BaseSnapshotId)?.Kind == HistoryNodeKinds.Snapshot)
                return node.BaseSnapshotId;
            cursor = node.Kind == HistoryNodeKinds.Mapping && node.ProjectNodeId != Guid.Empty
                ? node.ProjectNodeId
                : node.ParentId;
        }
        return Guid.Empty;
    }

    internal HistoryMaterializedState MaterializeState(Guid targetId, Guid currentId = default,
        HistoryMaterializedState? currentState = null, bool useCache = true, ProjectJSONStructure? projectOverride = null)
    {
        if (targetId == OriginSnapshotId)
            return CreateOriginState(currentState, projectOverride);

        var db = _db ?? throw new InvalidOperationException("History index database is not open.");
        var targetNode = db.GetNode(targetId) ?? throw new KeyNotFoundException($"Project history node '{targetId}' was not found.");

        // L1: Rolling in-memory snapshot cache
        if (useCache && TryGetCachedState(targetId, out var cached) && cached is not null)
            return cached;

        // L2: Bidirectional patch delta via LCA if close to current state and all reverse steps have rollback values
        if (currentId != Guid.Empty && currentState is not null && currentId != targetId
            && TryBuildDeltaPath(db, currentId, targetId, out var reverseSteps, out var forwardSteps)
            && reverseSteps.Count + forwardSteps.Count <= MaxBidirectionalPatchDistance)
        {
            var options = ProjectPersistenceService.Options;
            var reverseDocs = new List<HistoryPatchDocument>(reverseSteps.Count);
            bool allRollbackAvailable = true;
            foreach (var step in reverseSteps)
            {
                var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, step.RelativePath);
                var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryPatchDocument>(abs, step.Sha256, options);
                if (doc.BeforeValues is null)
                {
                    allRollbackAvailable = false;
                    break;
                }
                reverseDocs.Add(doc);
            }

            if (allRollbackAvailable)
            {
                var working = currentState.DeepClone();
                foreach (var doc in reverseDocs)
                    ProjectHistoryPatchCodec.ApplyOps(working, doc.BeforeValues!);
                foreach (var step in forwardSteps)
                {
                    var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, step.RelativePath);
                    var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryPatchDocument>(abs, step.Sha256, options);
                    ProjectHistoryPatchCodec.ApplyOps(working, doc.Forward);
                }
                ApplyNodeMetadata(targetNode, working);
                if (useCache) CacheState(targetId, working);
                return working;
            }
        }

        // L3: Reconstruct from nearest ancestor full snapshot + forward patch replay
        var state = MaterializeFromBaseSnapshot(db, targetNode, currentState, projectOverride);
        if (useCache) CacheState(targetId, state);
        return state;
    }

    private HistoryMaterializedState MaterializeFromBaseSnapshot(ProjectHistoryIndexDatabase db, HistoryIndexNode targetNode,
        HistoryMaterializedState? currentState = null, ProjectJSONStructure? projectOverride = null)
    {
        var options = ProjectPersistenceService.Options;
        if (targetNode.Kind == HistoryNodeKinds.Snapshot)
        {
            var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, targetNode.RelativePath);
            var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistorySnapshotDocument>(abs, targetNode.Sha256, options);
            var state = HistoryMaterializedState.FromSnapshot(doc);
            ApplyNodeMetadata(targetNode, state);
            return state;
        }

        if (targetNode.Kind == HistoryNodeKinds.Mapping)
        {
            var mappedProjectId = targetNode.ProjectNodeId != Guid.Empty && db.GetNode(targetNode.ProjectNodeId) is not null
                ? targetNode.ProjectNodeId
                : ResolveUnderlyingProjectNodeId(db, targetNode.ParentId);
            HistoryMaterializedState mappedState;
            if (mappedProjectId != Guid.Empty && db.GetNode(mappedProjectId) is { } mappedNode)
                mappedState = MaterializeFromBaseSnapshot(db, mappedNode, currentState, projectOverride);
            else
                mappedState = CreateOriginState(currentState, projectOverride);
            ApplyNodeMetadata(targetNode, mappedState);
            return mappedState;
        }

        // Walk up parent chain to find the nearest snapshot ancestor (fallback to virtual Origin snapshot if missing).
        var patchChain = new Stack<HistoryIndexNode>();
        HistoryIndexNode? cursor = targetNode;
        HistoryIndexNode? baseSnap = null;
        var visited = new HashSet<Guid>();
        while (cursor is not null && visited.Add(cursor.Id))
        {
            if (cursor.Kind == HistoryNodeKinds.Snapshot)
            {
                baseSnap = cursor;
                break;
            }
            if (cursor.Kind == HistoryNodeKinds.Mapping)
            {
                var nextId = cursor.ProjectNodeId != Guid.Empty ? cursor.ProjectNodeId : cursor.ParentId;
                cursor = nextId != Guid.Empty ? db.GetNode(nextId) : null;
                continue;
            }
            patchChain.Push(cursor);
            cursor = cursor.ParentId != Guid.Empty ? db.GetNode(cursor.ParentId) : null;
        }

        HistoryMaterializedState working;
        if (baseSnap is null)
        {
            working = CreateOriginState(currentState, projectOverride);
        }
        else
        {
            var baseAbs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, baseSnap.RelativePath);
            var baseDoc = ProjectHistoryPatchCodec.ReadJsonVerified<HistorySnapshotDocument>(baseAbs, baseSnap.Sha256, options);
            working = HistoryMaterializedState.FromSnapshot(baseDoc);
        }
        while (patchChain.Count > 0)
        {
            var step = patchChain.Pop();
            var stepAbs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, step.RelativePath);
            var patchDoc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryPatchDocument>(stepAbs, step.Sha256, options);
            ProjectHistoryPatchCodec.ApplyOps(working, patchDoc.Forward);
        }
        ApplyNodeMetadata(targetNode, working);
        return working;
    }

    private static bool TryBuildDeltaPath(ProjectHistoryIndexDatabase db, Guid fromId, Guid toId,
        out List<HistoryIndexNode> reverseSteps, out List<HistoryIndexNode> forwardSteps)
    {
        reverseSteps = [];
        forwardSteps = [];

        // Walk from fromId to root collecting ancestors (bounded).
        var fromAncestors = new Dictionary<Guid, int>();
        var fromChain = new List<HistoryIndexNode>();
        var cursor = fromId;
        for (int i = 0; i <= MaxBidirectionalPatchDistance && cursor != Guid.Empty; i++)
        {
            var node = db.GetNode(cursor);
            if (node is null) break;
            fromAncestors[cursor] = i;
            fromChain.Add(node);
            cursor = node.ParentId;
        }

        // Walk from toId upward to find LCA.
        var toChain = new List<HistoryIndexNode>();
        cursor = toId;
        int lcaFromIndex = -1;
        for (int i = 0; i <= MaxBidirectionalPatchDistance && cursor != Guid.Empty; i++)
        {
            if (fromAncestors.TryGetValue(cursor, out var foundIndex))
            {
                lcaFromIndex = foundIndex;
                break;
            }
            var node = db.GetNode(cursor);
            if (node is null) break;
            toChain.Add(node);
            cursor = node.ParentId;
        }

        if (lcaFromIndex < 0) return false;

        for (int i = 0; i < lcaFromIndex; i++)
        {
            if (fromChain[i].Kind != HistoryNodeKinds.Patch) return false;
            reverseSteps.Add(fromChain[i]);
        }
        for (int i = toChain.Count - 1; i >= 0; i--)
        {
            if (toChain[i].Kind != HistoryNodeKinds.Patch) return false;
            forwardSteps.Add(toChain[i]);
        }
        return true;
    }

    private static void ApplyNodeMetadata(HistoryIndexNode node, HistoryMaterializedState state)
    {
        state.Timeline.SnapshotID = node.Id;
        state.Timeline.PreviousSnapshot = node.ParentId;
        state.Timeline.SavedAt = node.SavedAtLocal != default ? node.SavedAtLocal : node.SavedAtUtc.ToLocalTime();
        state.Timeline.ChangeReason = node.ChangeReason;
        state.Timeline.DetailedChangeReason = node.DetailedChangeReason;
        state.Timeline.Operator = node.Operator;
        state.Timeline.OperatorDetailName = node.OperatorDetailName;
        state.Timeline.ChangedByUser = node.ChangedByUser;
        state.Timeline.ChangedByUserDisplayName = node.ChangedByUserName;
        state.Timeline.ProjectSettings = HistoryProjectMetadata.CloneSettings(state.Project.Settings);
    }

    internal void DeleteNodesOffline(IEnumerable<Guid> idsToDelete, Guid currentId)
    {
        var db = RequireDb();
        var targets = idsToDelete.Where(id => id != Guid.Empty && id != currentId).Distinct().ToHashSet();
        if (targets.Count == 0) return;

        var options = ProjectPersistenceService.Options;
        var allNodes = db.GetAllNodes().ToDictionary(n => n.Id);
        var childrenByParent = new Dictionary<Guid, List<HistoryIndexNode>>();
        foreach (var node in allNodes.Values)
        {
            if (!childrenByParent.TryGetValue(node.ParentId, out var list))
                childrenByParent[node.ParentId] = list = [];
            list.Add(node);
        }

        // First: materialize any surviving direct child of a deleted node into a full snapshot so it stays 100% self-contained.
        var promotedSnapshots = new HashSet<Guid>();
        foreach (var targetId in targets)
        {
            if (!childrenByParent.TryGetValue(targetId, out var children)) continue;
            foreach (var child in children.Where(c => !targets.Contains(c.Id)))
            {
                if (child.Kind == HistoryNodeKinds.Patch)
                {
                    var state = MaterializeFromBaseSnapshot(db, child);
                    var relPath = ProjectHistoryPatchCodec.BuildRelativePath(
                        child.SavedAtLocal != default ? child.SavedAtLocal : child.SavedAtUtc.ToLocalTime(),
                        HistoryNodeKinds.Snapshot, child.Id);
                    var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, relPath);
                    var doc = new HistorySnapshotDocument
                    {
                        Id = child.Id, ParentId = child.ParentId, SavedAtUtc = child.SavedAtUtc, SavedAtLocal = child.SavedAtLocal,
                        ChangeReason = child.ChangeReason, DetailedChangeReason = child.DetailedChangeReason,
                        Operator = child.Operator, OperatorDetailName = child.OperatorDetailName,
                        ChangedByUser = child.ChangedByUser, ChangedByUserDisplayName = child.ChangedByUserName,
                        RpcDomain = child.RpcDomain, RpcOperation = child.RpcOperation, SnapshotReason = HistorySnapshotReasons.Rebase,
                        Project = state.Project, Timeline = state.Timeline, Assets = state.Assets,
                        Resources = state.Resources, ResourceRevision = state.ResourceRevision,
                        ClipCount = child.ClipCount, SoundtrackCount = child.SoundtrackCount,
                        AssetCount = child.AssetCount, ResourceCount = child.ResourceCount,
                        Duration = child.Duration, AudioDuration = child.AudioDuration
                    };
                    var (sha, size) = ProjectHistoryPatchCodec.WriteJsonAtomic(absPath, doc, options);
                    var oldPatchAbs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, child.RelativePath);
                    child.Kind = HistoryNodeKinds.Snapshot;
                    child.BaseSnapshotId = child.Id;
                    child.RelativePath = relPath;
                    child.SnapshotReason = HistorySnapshotReasons.Rebase;
                    child.FileSizeBytes = size;
                    child.Sha256 = sha;
                    db.ReplaceNodeWithSnapshot(child, ProjectHistoryIndexDatabase.CollectResourceRefs(state.Resources));
                    if (!string.Equals(oldPatchAbs, absPath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldPatchAbs))
                        File.Delete(oldPatchAbs);
                    promotedSnapshots.Add(child.Id);
                    PropagateBaseSnapshot(db, childrenByParent, targets, child.Id, child.Id);
                }
            }
        }

        // Second: reparent surviving children to nearest surviving ancestor and remove target nodes.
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
                {
                    var baseId = child.Kind == HistoryNodeKinds.Snapshot || promotedSnapshots.Contains(child.Id)
                        ? child.Id : child.BaseSnapshotId;
                    if (targets.Contains(baseId) && newParent != Guid.Empty && allNodes.TryGetValue(newParent, out var np))
                        baseId = np.Kind == HistoryNodeKinds.Snapshot ? np.Id : np.BaseSnapshotId;
                    db.ReparentAndRebase(child.Id, newParent, baseId);
                    if (child.Kind == HistoryNodeKinds.Mapping && targets.Contains(child.ProjectNodeId))
                        db.UpdateMappedProjectNode(child.Id, ResolveUnderlyingProjectNodeId(db, newParent), baseId);
                }
            }

            try
            {
                var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, target.RelativePath);
                if (File.Exists(abs)) File.Delete(abs);
            }
            catch (Exception ex) { Logger.Log(ex, $"Delete history file for {targetId}"); }

            db.DeleteNodeRecord(targetId);
            _memoryCache.Remove(targetId);
        }

        // Clean cache order entries referencing deleted nodes.
        var cur = _cacheOrder.First;
        while (cur is not null)
        {
            var next = cur.Next;
            if (targets.Contains(cur.Value)) _cacheOrder.Remove(cur);
            cur = next;
        }

        ProjectHistoryResourceFiles.CollectGarbage(HistoryRoot, db);
    }

    private static void PropagateBaseSnapshot(ProjectHistoryIndexDatabase db,
        Dictionary<Guid, List<HistoryIndexNode>> childrenByParent, HashSet<Guid> deletedTargets, Guid parentId, Guid newBaseId)
    {
        if (!childrenByParent.TryGetValue(parentId, out var children)) return;
        foreach (var child in children)
        {
            if (deletedTargets.Contains(child.Id) || child.Kind == HistoryNodeKinds.Snapshot) continue;
            db.UpdateBaseSnapshot(child.Id, newBaseId);
            PropagateBaseSnapshot(db, childrenByParent, deletedTargets, child.Id, newBaseId);
        }
    }

    internal void DeleteSingleUncommittedNode(Guid id)
    {
        if (_db is null) return;
        var node = _db.GetNode(id);
        if (node is null) return;
        try
        {
            var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, node.RelativePath);
            if (File.Exists(abs)) File.Delete(abs);
        }
        catch (Exception ex) { Logger.Log(ex, $"Delete rolled-back history node {id}"); }
        _db.DeleteNodeRecord(id);
        if (_memoryCache.Remove(id, out var entry))
            _cacheOrder.Remove(entry.Node);
    }

    internal HistoryGraphResponse GetGraph(Guid currentId)
    {
        if (_db is null)
        {
            var originOnly = CreateOriginGraphNode(isCurrent: true, nextSnapshotIds: []);
            return new()
            {
                History = new()
                {
                    State = new()
                    {
                        CurrentSnapshotId = OriginSnapshotId,
                        CanUndo = false,
                        CanRedo = false
                    },
                    Nodes = [originOnly]
                },
                Edges = []
            };
        }

        var all = _db.GetAllNodes();
        var byId = all.ToDictionary(n => n.Id);
        var children = new Dictionary<Guid, List<Guid>> { [OriginSnapshotId] = [] };
        foreach (var node in all) children[node.Id] = [];

        foreach (var node in all)
        {
            var effectiveParent = node.ParentId != Guid.Empty && byId.ContainsKey(node.ParentId)
                ? node.ParentId
                : OriginSnapshotId;
            children[effectiveParent].Add(node.Id);
        }

        var effectiveCurrentId = currentId != Guid.Empty && byId.ContainsKey(currentId)
            ? currentId
            : OriginSnapshotId;

        var currentPath = new HashSet<Guid> { OriginSnapshotId };
        for (var cursor = effectiveCurrentId; cursor != OriginSnapshotId && currentPath.Add(cursor)
            && byId.TryGetValue(cursor, out var entry);
            cursor = entry.ParentId != Guid.Empty && byId.ContainsKey(entry.ParentId) ? entry.ParentId : OriginSnapshotId) { }

        var nodes = all.Select(n => new ProjectHistoryNode
        {
            SnapshotId = n.Id,
            PreviousSnapshotId = n.ParentId != Guid.Empty && byId.ContainsKey(n.ParentId) ? n.ParentId : OriginSnapshotId,
            NextSnapshotIds = children[n.Id],
            SavedAtUtc = n.SavedAtUtc == default ? default : n.SavedAtUtc.ToUniversalTime(),
            ChangeReason = n.ChangeReason,
            DetailedChangeReason = n.DetailedChangeReason,
            ChangedBy = string.IsNullOrWhiteSpace(n.ChangedByUserName) ? "Anonymous" : n.ChangedByUserName,
            ChangedByUserId = n.ChangedByUser,
            IsCurrentSnapshot = n.Id == effectiveCurrentId,
            NodeKind = n.Kind,
            RpcDomain = n.RpcDomain,
            RpcOperation = n.RpcOperation,
            SnapshotReason = n.SnapshotReason,
            ResourceCount = n.ResourceCount,
            ResourceHistoryNodeId = n.ResourceHistoryNodeId,
            MappedProjectNodeId = n.ProjectNodeId
        }).OrderByDescending(x => x.SavedAtUtc == default ? DateTime.MaxValue : x.SavedAtUtc)
            .ThenByDescending(x => x.SnapshotId.ToString())
            .ToList();

        nodes.Add(CreateOriginGraphNode(isCurrent: effectiveCurrentId == OriginSnapshotId, nextSnapshotIds: children[OriginSnapshotId]));

        return new()
        {
            History = new()
            {
                State = new()
                {
                    CurrentSnapshotId = effectiveCurrentId,
                    CanUndo = Previous(effectiveCurrentId).HasValue,
                    CanRedo = Next(effectiveCurrentId) != Guid.Empty
                },
                Nodes = nodes
            },
            Edges = nodes.SelectMany(n => n.NextSnapshotIds.Select(next => new HistoryGraphLink
            {
                From = n.SnapshotId,
                To = next,
                IsCurrentPath = currentPath.Contains(n.SnapshotId) && currentPath.Contains(next)
            })).ToList()
        };
    }

    internal static ProjectHistoryNode CreateOriginGraphNode(bool isCurrent, List<Guid> nextSnapshotIds) => new()
    {
        SnapshotId = OriginSnapshotId,
        PreviousSnapshotId = OriginSnapshotId,
        NextSnapshotIds = nextSnapshotIds,
        SavedAtUtc = default,
        ChangeReason = "Origin",
        ChangedBy = "System",
        ChangedByUserId = Guid.Empty,
        IsCurrentSnapshot = isCurrent,
        NodeKind = HistoryNodeKinds.Snapshot,
        RpcOperation = string.Empty,
        SnapshotReason = HistorySnapshotReasons.Origin,
        ResourceCount = 0
    };

    internal ProjectStatisticsInput BuildStatistics(ProjectJSONStructure project)
    {
        var nodes = _db?.GetAllNodes() ?? [];
        var snapshots = nodes.Select(n => new DraftStatisticsSnapshot
        {
            SnapshotId = n.Id,
            PreviousSnapshotId = n.ParentId,
            SavedAt = n.SavedAtLocal != default ? n.SavedAtLocal : n.SavedAtUtc.ToLocalTime(),
            ChangeReason = n.ChangeReason?.Trim() ?? "",
            ChangedBy = n.ChangedByUserName?.Trim() ?? "",
            ChangedByUserId = n.ChangedByUser,
            Operator = n.Operator,
            OperatorDetailName = n.OperatorDetailName?.Trim() ?? "",
            ClipCount = n.ClipCount,
            SoundtrackCount = n.SoundtrackCount,
            Duration = Math.Max(n.Duration, n.AudioDuration)
        }).ToList();

        return new ProjectStatisticsInput
        {
            ProjectId = project.ProjectUniqueId,
            EstimatedCreatedOn = Directory.GetCreationTime(_storage.Root),
            InvalidSnapshotCount = 0,
            Snapshots = snapshots
        };
    }
}

public static class ProjectHistoryStore
{
    public static readonly Guid OriginSnapshotId = ProjectHistoryService.OriginSnapshotId;
    public const int FullSnapshotPatchThreshold = ProjectHistoryService.FullSnapshotPatchThreshold;
    public static readonly TimeSpan FullSnapshotTimeThreshold = ProjectHistoryService.FullSnapshotTimeThreshold;
    public const int DefaultMemorySnapshotCacheCapacity = ProjectHistoryService.DefaultMemorySnapshotCacheCapacity;
    public const int MaxMemorySnapshotCacheCapacity = ProjectHistoryService.MaxMemorySnapshotCacheCapacity;

    public static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadForRender(
        string projectPath, ProjectJSONStructure project, JsonSerializerOptions options, string source = "timeline")
    {
        if (string.Equals(source, "timeline", StringComparison.OrdinalIgnoreCase))
            return ProjectSnapshotStore.ReadForRender(projectPath, project, options, "timeline");

        if (source.StartsWith("snapshot:", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(source["snapshot:".Length..], out var requestedId)
            && requestedId == OriginSnapshotId)
        {
            var origin = HistoryMaterializedState.CreateOrigin(HistoryProjectMetadata.Capture(project));
            Logger.Log($"[Render] Using virtual origin snapshot ({OriginSnapshotId}) for '{projectPath}'.");
            return (origin.Timeline, origin.Assets);
        }

        var historyRoot = Path.Combine(projectPath, ProjectHistoryService.HistoryDirectoryName);
        if (!ProjectHistoryIndexDatabase.Exists(historyRoot) && !ProjectHistoryIndexDatabase.HasHistoryJsonFiles(historyRoot))
            return ProjectSnapshotStore.ReadForRender(projectPath, project, options, source);

        var storage = new ProjectPersistenceService(projectPath);
        var history = new ProjectHistoryService(storage);
        history.OpenOrCreate(readOnly: true, preferredCurrentId: project.LastSnapshotID);
        try
        {
            if (!history.HasDatabase)
                return ProjectSnapshotStore.ReadForRender(projectPath, project, options, source);

            if (source.StartsWith("snapshot:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(source["snapshot:".Length..], out var nodeId))
                    throw new ArgumentException("timelineSource requires a valid snapshot ID after 'snapshot:'.");
                if (!history.Exists(nodeId))
                    throw new DirectoryNotFoundException($"Project snapshot '{nodeId}' was not found.");
                var state = history.MaterializeState(nodeId, useCache: false, projectOverride: project);
                Logger.Log($"[Render] Using project history node {nodeId} from '{historyRoot}'.");
                return (state.Timeline, state.Assets);
            }

            if (!string.Equals(source, "latest", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("timelineSource must be 'timeline', 'latest', or 'snapshot:<id>'.");

            var pointer = history.ReadPointers(1).FirstOrDefault();
            if (pointer is null)
            {
                if (!project.NormallyExited && history.Database!.GetNodeCount() > 0)
                    throw new InvalidDataException("The current project snapshot is unknown. Open the project to recover it before rendering the latest state.");
                return ProjectSnapshotStore.ReadForRender(projectPath, project, options, "timeline");
            }

            var timelinePath = Path.Combine(projectPath, "timeline.json");
            var assetsPath = Path.Combine(projectPath, "assets.json");
            if (project.NormallyExited && !pointer.IsDirty
                || pointer.UpdatedAtUtc != default && File.Exists(timelinePath) && File.Exists(assetsPath)
                    && File.GetLastWriteTimeUtc(timelinePath) > pointer.UpdatedAtUtc.ToUniversalTime()
                    && File.GetLastWriteTimeUtc(assetsPath) > pointer.UpdatedAtUtc.ToUniversalTime())
                return ProjectSnapshotStore.ReadForRender(projectPath, project, options, "timeline");

            if (!history.Exists(pointer.NodeId))
                throw new DirectoryNotFoundException($"Project snapshot '{pointer.NodeId}' was not found.");
            var latestState = history.MaterializeState(pointer.NodeId, useCache: false, projectOverride: project);
            Logger.Log($"[Render] Using current project history node {pointer.NodeId} from '{historyRoot}'.");
            return (latestState.Timeline, latestState.Assets);
        }
        finally
        {
            history.ReleaseDatabase();
        }
    }

    internal static HistoryGraphResponse ReadLegacyGraph(string root, ProjectJSONStructure project)
    {
        var mapping = project.SnapshotIDMapping;
        if (mapping.Count == 0)
            mapping = ProjectJSONStructure.RebuildSnapshotMappingFromSlots(root, ProjectPersistenceService.Options);
        var slotsRoot = Path.Combine(root, "saveSlots");
        var records = new Dictionary<Guid, SnapshotManifest>();
        if (Directory.Exists(slotsRoot))
        {
            foreach (var path in Directory.EnumerateDirectories(slotsRoot, "slot_*"))
            {
                var meta = ProjectSnapshotStore.TryReadMetadata(path, ProjectPersistenceService.Options);
                if (meta is not null && meta.SnapshotID != Guid.Empty)
                    records[meta.SnapshotID] = meta;
            }
        }
        var effectiveCurrentId = project.LastSnapshotID != Guid.Empty && mapping.ContainsKey(project.LastSnapshotID)
            ? project.LastSnapshotID
            : OriginSnapshotId;
        var originChildren = mapping
            .Where(x => x.Value.Previous == Guid.Empty || !mapping.ContainsKey(x.Value.Previous))
            .Select(x => x.Key)
            .ToList();
        var currentPath = new HashSet<Guid> { OriginSnapshotId };
        for (var c = effectiveCurrentId; c != OriginSnapshotId && currentPath.Add(c) && mapping.TryGetValue(c, out var e);
            c = e.Previous != Guid.Empty && mapping.ContainsKey(e.Previous) ? e.Previous : OriginSnapshotId) { }
        var nodes = mapping.Select(x =>
        {
            records.TryGetValue(x.Key, out var m);
            var effectiveParent = x.Value.Previous != Guid.Empty && mapping.ContainsKey(x.Value.Previous)
                ? x.Value.Previous
                : OriginSnapshotId;
            return new ProjectHistoryNode
            {
                SnapshotId = x.Key,
                PreviousSnapshotId = effectiveParent,
                NextSnapshotIds = [.. x.Value.Next],
                SavedAtUtc = m is null || m.SavedAt == default ? default : m.SavedAt.ToUniversalTime(),
                ChangeReason = m?.ChangeReason ?? "",
                DetailedChangeReason = m?.DetailedChangeReason ?? "",
                ChangedBy = string.IsNullOrWhiteSpace(m?.ChangedByUserDisplayName) ? "Anonymous" : m.ChangedByUserDisplayName,
                ChangedByUserId = m?.ChangedByUser ?? Guid.Empty,
                IsCurrentSnapshot = x.Key == effectiveCurrentId,
                NodeKind = HistoryNodeKinds.Snapshot,
                SnapshotReason = HistorySnapshotReasons.Migration
            };
        }).OrderByDescending(x => x.SavedAtUtc == default ? DateTime.MaxValue : x.SavedAtUtc)
            .ThenByDescending(x => x.SnapshotId.ToString())
            .ToList();
        nodes.Add(ProjectHistoryService.CreateOriginGraphNode(
            isCurrent: effectiveCurrentId == OriginSnapshotId,
            nextSnapshotIds: originChildren));
        return new()
        {
            History = new()
            {
                State = new()
                {
                    CurrentSnapshotId = effectiveCurrentId,
                    CanUndo = effectiveCurrentId != OriginSnapshotId,
                    CanRedo = effectiveCurrentId == OriginSnapshotId
                        ? originChildren.Any(records.ContainsKey)
                        : mapping.TryGetValue(effectiveCurrentId, out var cur2) && cur2.Next.Any(records.ContainsKey)
                },
                Nodes = nodes
            },
            Edges = nodes.SelectMany(n => n.NextSnapshotIds.Select(next => new HistoryGraphLink
            {
                From = n.SnapshotId, To = next, IsCurrentPath = currentPath.Contains(n.SnapshotId) && currentPath.Contains(next)
            })).ToList()
        };
    }
}

public sealed class ProjectHistoryPatchOpSummary
{
    public string Op { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
}

public sealed class ProjectHistoryNodeDetail
{
    public Guid SnapshotId { get; init; }
    public Guid ParentId { get; init; }
    public Guid BaseSnapshotId { get; init; }
    public string NodeKind { get; init; } = HistoryNodeKinds.Snapshot;
    public DateTime SavedAtLocal { get; init; }
    public DateTime SavedAtUtc { get; init; }
    public string ChangeReason { get; init; } = string.Empty;
    public string DetailedChangeReason { get; init; } = string.Empty;
    public string ChangedBy { get; init; } = string.Empty;
    public Guid ChangedByUserId { get; init; }
    public ClipChangeOperatorKind Operator { get; init; }
    public string OperatorDetailName { get; init; } = string.Empty;
    public string RpcDomain { get; init; } = string.Empty;
    public string RpcOperation { get; init; } = string.Empty;
    public string RpcParametersSummary { get; init; } = string.Empty;
    public string SnapshotReason { get; init; } = string.Empty;
    public int ClipCount { get; init; }
    public int SoundtrackCount { get; init; }
    public int AssetCount { get; init; }
    public int ResourceCount { get; init; }
    public uint Duration { get; init; }
    public uint AudioDuration { get; init; }
    public long FileSizeBytes { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public bool FileExists { get; init; }
    public bool HasBeforeValues { get; init; }
    public int BeforeValuesCount { get; init; }
    public Guid MappedProjectNodeId { get; init; }
    public Guid ResourceHistoryNodeId { get; init; }
    public List<ProjectHistoryPatchOpSummary> PatchOperations { get; init; } = [];
    public string? ReadError { get; init; }
}

public static class ProjectHistoryReader
{
    public static HistoryGraphResponse Read(string root)
    {
        var storage = new ProjectPersistenceService(root);
        var project = storage.ReadProject();
        if (ProjectHistoryIndexDatabase.Exists(storage.HistoryRoot) || ProjectHistoryIndexDatabase.HasHistoryJsonFiles(storage.HistoryRoot))
        {
            var history = new ProjectHistoryService(storage);
            history.OpenOrCreate(readOnly: true, preferredCurrentId: project.LastSnapshotID);
            try
            {
                if (history.HasDatabase)
                    return history.GetGraph(project.LastSnapshotID);
            }
            finally
            {
                history.ReleaseDatabase();
            }
        }
        return ProjectHistoryStore.ReadLegacyGraph(root, project);
    }

    public static ProjectHistoryNodeDetail? ReadNodeDetail(string root, Guid snapshotId)
    {
        if (snapshotId == ProjectHistoryService.OriginSnapshotId)
        {
            return new ProjectHistoryNodeDetail
            {
                SnapshotId = ProjectHistoryService.OriginSnapshotId,
                ParentId = ProjectHistoryService.OriginSnapshotId,
                BaseSnapshotId = ProjectHistoryService.OriginSnapshotId,
                NodeKind = HistoryNodeKinds.Snapshot,
                ChangeReason = "Origin",
                ChangedBy = "System",
                SnapshotReason = HistorySnapshotReasons.Origin,
                FileExists = false
            };
        }

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return null;

        var storage = new ProjectPersistenceService(root);
        if (ProjectHistoryIndexDatabase.Exists(storage.HistoryRoot) || ProjectHistoryIndexDatabase.HasHistoryJsonFiles(storage.HistoryRoot))
        {
            var history = new ProjectHistoryService(storage);
            history.OpenOrCreate(readOnly: true);
            try
            {
                var node = history.GetNode(snapshotId);
                if (node is not null)
                    return BuildNodeDetailFromIndex(storage.HistoryRoot, node);
            }
            finally
            {
                history.ReleaseDatabase();
            }
        }

        return ReadLegacyNodeDetail(root, snapshotId);
    }

    private static ProjectHistoryNodeDetail BuildNodeDetailFromIndex(string historyRoot, HistoryIndexNode node)
    {
        string filePath = string.Empty;
        bool fileExists = false;
        string? readError = null;
        string rpcParamsSummary = string.Empty;
        string detailedChangeReason = node.DetailedChangeReason ?? string.Empty;
        string snapshotReason = node.SnapshotReason ?? string.Empty;
        bool hasBeforeValues = false;
        int beforeValuesCount = 0;
        var patchOps = new List<ProjectHistoryPatchOpSummary>();

        if (!string.IsNullOrWhiteSpace(node.RelativePath))
        {
            try
            {
                filePath = ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, node.RelativePath);
                fileExists = File.Exists(filePath);
            }
            catch (Exception ex)
            {
                readError = ex.Message;
            }
        }

        if (fileExists)
        {
            try
            {
                if (string.Equals(node.Kind, HistoryNodeKinds.Patch, StringComparison.OrdinalIgnoreCase))
                {
                    var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryPatchDocument>(filePath, null, ProjectPersistenceService.Options);
                    rpcParamsSummary = doc.RpcParametersSummary ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(detailedChangeReason) && !string.IsNullOrWhiteSpace(doc.DetailedChangeReason))
                        detailedChangeReason = doc.DetailedChangeReason;
                    hasBeforeValues = doc.BeforeValues is { Count: > 0 };
                    beforeValuesCount = doc.BeforeValues?.Count ?? 0;
                    foreach (var op in doc.Forward ?? [])
                        patchOps.Add(FormatPatchOp(op));
                }
                else if (string.Equals(node.Kind, HistoryNodeKinds.Mapping, StringComparison.OrdinalIgnoreCase))
                {
                    var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryMappingSnapshotDocument>(filePath, null, ProjectPersistenceService.Options);
                    rpcParamsSummary = doc.RpcParametersSummary ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(detailedChangeReason) && !string.IsNullOrWhiteSpace(doc.DetailedChangeReason))
                        detailedChangeReason = doc.DetailedChangeReason;
                }
                else
                {
                    var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistorySnapshotDocument>(filePath, null, ProjectPersistenceService.Options);
                    if (string.IsNullOrWhiteSpace(detailedChangeReason) && !string.IsNullOrWhiteSpace(doc.DetailedChangeReason))
                        detailedChangeReason = doc.DetailedChangeReason;
                    if (string.IsNullOrWhiteSpace(snapshotReason) && !string.IsNullOrWhiteSpace(doc.SnapshotReason))
                        snapshotReason = doc.SnapshotReason;
                }
            }
            catch (Exception ex)
            {
                readError = ex.Message;
            }
        }

        return new ProjectHistoryNodeDetail
        {
            SnapshotId = node.Id,
            ParentId = node.ParentId,
            BaseSnapshotId = node.BaseSnapshotId,
            NodeKind = node.Kind,
            SavedAtLocal = node.SavedAtLocal != default ? node.SavedAtLocal : (node.SavedAtUtc != default ? node.SavedAtUtc.ToLocalTime() : default),
            SavedAtUtc = node.SavedAtUtc,
            ChangeReason = node.ChangeReason ?? string.Empty,
            DetailedChangeReason = detailedChangeReason,
            ChangedBy = string.IsNullOrWhiteSpace(node.ChangedByUserName) ? "Anonymous" : node.ChangedByUserName,
            ChangedByUserId = node.ChangedByUser,
            Operator = node.Operator,
            OperatorDetailName = node.OperatorDetailName ?? string.Empty,
            RpcDomain = node.RpcDomain ?? string.Empty,
            RpcOperation = node.RpcOperation ?? string.Empty,
            RpcParametersSummary = rpcParamsSummary,
            SnapshotReason = snapshotReason,
            ClipCount = node.ClipCount,
            SoundtrackCount = node.SoundtrackCount,
            AssetCount = node.AssetCount,
            ResourceCount = node.ResourceCount,
            Duration = node.Duration,
            AudioDuration = node.AudioDuration,
            FileSizeBytes = node.FileSizeBytes > 0 ? node.FileSizeBytes : (fileExists ? new FileInfo(filePath).Length : 0),
            RelativePath = node.RelativePath ?? string.Empty,
            FilePath = filePath,
            FileExists = fileExists,
            HasBeforeValues = hasBeforeValues,
            BeforeValuesCount = beforeValuesCount,
            MappedProjectNodeId = node.ProjectNodeId,
            ResourceHistoryNodeId = node.ResourceHistoryNodeId,
            PatchOperations = patchOps,
            ReadError = readError
        };
    }

    private static ProjectHistoryNodeDetail? ReadLegacyNodeDetail(string root, Guid snapshotId)
    {
        var slotDir = Path.Combine(root, "saveSlots", $"slot_{snapshotId:D}");
        if (!Directory.Exists(slotDir))
            return null;

        var meta = ProjectSnapshotStore.TryReadMetadata(slotDir, ProjectPersistenceService.Options);
        var timelinePath = Path.Combine(slotDir, "timeline.json");
        var metaPath = Path.Combine(slotDir, "meta.json");
        var targetFile = File.Exists(timelinePath) ? timelinePath : (File.Exists(metaPath) ? metaPath : string.Empty);
        bool exists = !string.IsNullOrEmpty(targetFile) && File.Exists(targetFile);

        return new ProjectHistoryNodeDetail
        {
            SnapshotId = snapshotId,
            ParentId = meta?.PreviousSnapshot ?? Guid.Empty,
            BaseSnapshotId = snapshotId,
            NodeKind = HistoryNodeKinds.Snapshot,
            SavedAtLocal = meta?.SavedAt ?? default,
            SavedAtUtc = meta is not null && meta.SavedAt != default ? meta.SavedAt.ToUniversalTime() : default,
            ChangeReason = meta?.ChangeReason ?? string.Empty,
            DetailedChangeReason = meta?.DetailedChangeReason ?? string.Empty,
            ChangedBy = string.IsNullOrWhiteSpace(meta?.ChangedByUserDisplayName) ? "Anonymous" : meta.ChangedByUserDisplayName,
            ChangedByUserId = meta?.ChangedByUser ?? Guid.Empty,
            Operator = meta?.Operator ?? ClipChangeOperatorKind.User,
            OperatorDetailName = meta?.OperatorDetailName ?? string.Empty,
            SnapshotReason = HistorySnapshotReasons.Migration,
            FileSizeBytes = exists ? new FileInfo(targetFile).Length : 0,
            RelativePath = exists ? Path.GetRelativePath(root, targetFile).Replace('\\', '/') : string.Empty,
            FilePath = targetFile,
            FileExists = exists
        };
    }

    private static ProjectHistoryPatchOpSummary FormatPatchOp(HistoryPatchOp op)
    {
        static string ShortId(Guid? id) => id is { } g && g != Guid.Empty ? g.ToString("D") : "-";
        static string Trunc(string? s, int max = 120)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= max ? s : s[..max] + "...";
        }
        static string JoinParts(params string?[] parts)
            => string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

        string target;
        string summary;
        switch (op.Op)
        {
            case HistoryPatchOpKinds.SetProjectSettings:
                target = "Project";
                summary = op.Project is { } proj
                    ? JoinParts(
                        proj.ProjectName is not null ? $"Name=\"{proj.ProjectName}\"" : null,
                        proj.Settings is { } s ? $"{s.Width}x{s.Height} @ {s.FrameRate:0.##}fps" : null,
                        !string.IsNullOrWhiteSpace(proj.Settings?.CoverPath) ? $"Cover=\"{proj.Settings.CoverPath}\"" : null)
                    : "Update project settings";
                break;
            case HistoryPatchOpKinds.ClipTiming:
            case HistoryPatchOpKinds.MoveClip:
            case HistoryPatchOpKinds.ResizeClip:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    op.TrackId is { } tr ? $"Track={tr}" : null,
                    op.SubLayerIndex is { } sl ? $"SubLayer={sl}" : null,
                    op.StartFrame is { } sf ? $"Start={sf}" : null,
                    op.DurationFrames is { } df ? $"Duration={df}" : null,
                    op.SourceStartFrame is { } ssf ? $"SourceStart={ssf}" : null);
                break;
            case HistoryPatchOpKinds.ClipGeometry:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    op.StartingX is { } sx ? $"StartingX={sx}" : null,
                    op.StartingY is { } sy ? $"StartingY={sy}" : null,
                    op.XPixels is { } gx ? $"X={gx}" : null,
                    op.YPixels is { } gy ? $"Y={gy}" : null,
                    op.WidthPixels is { } gw ? $"Width={gw}" : null,
                    op.HeightPixels is { } gh ? $"Height={gh}" : null,
                    op.Rotation is { } gr ? $"Rotation={gr:0.##}" : null,
                    op.Opacity is { } go ? $"Opacity={go:0.###}" : null);
                break;
            case HistoryPatchOpKinds.SetClipPosition:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    op.XPixels is { } x ? $"X={x}" : null,
                    op.YPixels is { } y ? $"Y={y}" : null);
                break;
            case HistoryPatchOpKinds.SetClipSize:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    op.WidthPixels is { } w ? $"Width={w}" : null,
                    op.HeightPixels is { } h ? $"Height={h}" : null);
                break;
            case HistoryPatchOpKinds.SetClipRotation:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Rotation={op.Rotation:0.##}";
                break;
            case HistoryPatchOpKinds.SetClipOpacity:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Opacity={op.Opacity:0.###}";
                break;
            case HistoryPatchOpKinds.RenameClip:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Name=\"{op.Name}\"";
                break;
            case HistoryPatchOpKinds.SetClipFilePath:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"FilePath=\"{Trunc(op.FilePath)}\"";
                break;
            case HistoryPatchOpKinds.SetClipBindedSoundTrack:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = op.Removed == true ? "BindedSoundTrack=<null>" : $"BindedSoundTrack=\"{op.BindedSoundTrack}\"";
                break;
            case HistoryPatchOpKinds.SetClipMetadata:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"MetaData[\"{op.FieldId}\"] = {(op.Removed == true ? "<removed>" : Trunc(op.Value?.GetRawText()))}";
                break;
            case HistoryPatchOpKinds.AddClipEffectProvider:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    op.Provider is { } addP ? $"Provider=\"{addP.Name}\" ({addP.TypeName})" : null,
                    op.ProviderIndex is { } addIdx ? $"Index={addIdx}" : null);
                break;
            case HistoryPatchOpKinds.RemoveClipEffectProvider:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = JoinParts(
                    $"Provider={ShortId(op.ProviderId)}",
                    op.ProviderIndex is { } remIdx ? $"Index={remIdx}" : null);
                break;
            case HistoryPatchOpKinds.UpsertClipEffectProvider:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = op.Provider is { } upP
                    ? $"Provider=\"{upP.Name}\" ({upP.TypeName}, Id={ShortId(upP.Id)})"
                    : $"Provider={ShortId(op.ProviderId)}";
                break;
            case HistoryPatchOpKinds.ReorderClipEffectProviders:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Order=[{string.Join(", ", (op.ProviderOrder ?? []).Select(id => ShortId(id)))}]";
                break;
            case HistoryPatchOpKinds.SetClipEffectProviderEnabled:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Provider={ShortId(op.ProviderId)}, Enabled={op.Enabled}";
                break;
            case HistoryPatchOpKinds.SetClipEffectProviderName:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Provider={ShortId(op.ProviderId)}, Name=\"{op.Name}\"";
                break;
            case HistoryPatchOpKinds.SetClipEffectFieldValue:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Provider={ShortId(op.ProviderId)}, Field=\"{op.FieldId}\" = {(op.Removed == true ? "<removed>" : Trunc(op.Value?.GetRawText()))}";
                break;
            case HistoryPatchOpKinds.SetClipEffectInputAnchor:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Provider={ShortId(op.ProviderId)}, InputAnchor={op.SourceId}";
                break;
            case HistoryPatchOpKinds.SetClipEffectAnchor:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = $"Provider={ShortId(op.ProviderId)}, Anchor=\"{op.FieldId}\" = {(op.Removed == true ? "<removed>" : op.SourceId)}";
                break;
            case HistoryPatchOpKinds.AddClip:
                target = $"Clip {ShortId(op.Clip?.Id ?? op.ClipId)}";
                summary = op.Clip is { } addedClip
                    ? JoinParts($"Name=\"{addedClip.Name}\"", $"Start={addedClip.StartFrame}", $"Duration={addedClip.Duration}")
                    : "Add clip";
                break;
            case HistoryPatchOpKinds.RemoveClip:
                target = $"Clip {ShortId(op.ClipId)}";
                summary = "Remove clip";
                break;
            case HistoryPatchOpKinds.UpsertSoundtrack:
                target = $"Soundtrack {op.Soundtrack?.Id ?? op.SoundtrackId ?? "-"}";
                summary = op.Soundtrack is { } st ? $"Name=\"{st.Name}\"" : "Upsert soundtrack";
                break;
            case HistoryPatchOpKinds.RemoveSoundtrack:
                target = $"Soundtrack {op.SoundtrackId ?? "-"}";
                summary = "Remove soundtrack";
                break;
            case HistoryPatchOpKinds.SetMutedTracks:
                target = "Timeline";
                summary = $"MutedTracks=[{string.Join(", ", op.MutedTracks ?? [])}]";
                break;
            case HistoryPatchOpKinds.SetDurations:
                target = "Timeline";
                summary = JoinParts(
                    op.Duration is { } d ? $"Duration={d}" : null,
                    op.AudioDuration is { } ad ? $"AudioDuration={ad}" : null);
                break;
            case HistoryPatchOpKinds.UpsertAsset:
                target = $"Asset {op.Asset?.AssetId ?? op.AssetId ?? "-"}";
                summary = op.Asset is { } asset ? JoinParts($"Name=\"{asset.Name}\"", !string.IsNullOrWhiteSpace(asset.Path) ? $"Path=\"{Trunc(asset.Path)}\"" : null) : "Upsert asset";
                break;
            case HistoryPatchOpKinds.RemoveAsset:
                target = $"Asset {op.AssetId ?? "-"}";
                summary = "Remove asset";
                break;
            case HistoryPatchOpKinds.UpsertResource:
                target = $"Resource {ShortId(op.Resource?.Id ?? op.ResourceId)}";
                summary = op.Resource is { } res ? $"Name=\"{res.Name}\" ({res.Kind})" : "Upsert resource";
                break;
            case HistoryPatchOpKinds.RemoveResource:
                target = $"Resource {ShortId(op.ResourceId)}";
                summary = "Remove resource";
                break;
            case HistoryPatchOpKinds.SetResourcePreview:
                target = $"Resource {ShortId(op.ResourceId)}";
                summary = JoinParts(
                    op.HasPreview is { } hp ? $"HasPreview={hp}" : null,
                    op.PreviewVersionId is { } pvid && pvid != Guid.Empty ? $"PreviewVersion={pvid:D}" : null);
                break;
            case HistoryPatchOpKinds.SetResourceRevision:
                target = "Resources";
                summary = $"Revision={op.ResourceRevision}";
                break;
            default:
                target = op.ClipId is not null ? $"Clip {ShortId(op.ClipId)}"
                    : op.ResourceId is not null ? $"Resource {ShortId(op.ResourceId)}"
                    : !string.IsNullOrWhiteSpace(op.AssetId) ? $"Asset {op.AssetId}"
                    : !string.IsNullOrWhiteSpace(op.SoundtrackId) ? $"Soundtrack {op.SoundtrackId}"
                    : "Project";
                summary = op.Op;
                break;
        }

        return new ProjectHistoryPatchOpSummary
        {
            Op = op.Op,
            Target = target,
            Summary = summary
        };
    }
}
