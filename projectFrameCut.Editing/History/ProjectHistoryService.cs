using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ProjectHistoryService
{
    internal const string HistoryDirectoryName = "history";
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

    internal bool Exists(Guid id) => _db?.GetNode(id) is not null;
    internal HistoryIndexNode? GetNode(Guid id) => _db?.GetNode(id);
    internal IEnumerable<Guid> NewestFirst => _db?.GetAllNodes().Select(n => n.Id) ?? [];
    internal Guid Previous(Guid id) => _db?.GetPrevious(id) ?? Guid.Empty;
    internal Guid Next(Guid id) => _db?.GetNext(id) ?? Guid.Empty;
    internal List<HistoryPointerRecord> ReadPointers(int limit = 16) => _db?.ReadPointers(limit) ?? [];

    internal HistoryPointerRecord RecordPointer(Guid nodeId, bool isDirty)
        => RequireDb().RecordPointer(nodeId, isDirty);

    internal string? DetermineSnapshotReason(Guid parentId, DateTime nowUtc, bool forceFullSnapshot, string reasonOverride, bool preferFullSnapshot)
    {
        var db = RequireDb();
        if (parentId == Guid.Empty)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Initial : reasonOverride;
        var parentNode = db.GetNode(parentId);
        if (parentNode is null || parentNode.BaseSnapshotId == Guid.Empty || db.GetNode(parentNode.BaseSnapshotId) is null)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Initial : reasonOverride;
        if (forceFullSnapshot)
            return string.IsNullOrEmpty(reasonOverride) ? HistorySnapshotReasons.Explicit : reasonOverride;
        if (db.GetChildrenCount(parentId) > 0)
            return HistorySnapshotReasons.BranchDivergence;
        var (_, _, lastSnapshotAtUtc, patchesSinceSnapshot, _) = db.ReadStateMeta();
        if (patchesSinceSnapshot >= FullSnapshotPatchThreshold - 1)
            return HistorySnapshotReasons.PeriodicCount;
        if (lastSnapshotAtUtc == default || (nowUtc - lastSnapshotAtUtc) >= FullSnapshotTimeThreshold)
            return HistorySnapshotReasons.PeriodicTime;
        if (preferFullSnapshot)
            return HistorySnapshotReasons.PatchTooLarge;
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

        List<HistoryPatchOp> forward = [];
        List<HistoryPatchOp> reverse = [];
        bool preferFull = false;
        if (beforeState is not null)
        {
            var diff = ProjectHistoryPatchCodec.ComputeDiff(beforeState, afterState);
            if (!diff.HasChanges && skipIfNoDiff && !metadata.ForceFullSnapshot)
                return null;
            forward = diff.Forward;
            reverse = diff.Reverse;
            preferFull = diff.PreferFullSnapshot;
        }

        var snapshotReason = DetermineSnapshotReason(parentId, savedAtUtc, metadata.ForceFullSnapshot, metadata.SnapshotReasonOverride, preferFull);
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
                Reverse = reverse,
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
            resourceRefs = ProjectHistoryPatchCodec.CollectResourceRefs(forward, reverse);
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

    internal HistoryMaterializedState MaterializeState(Guid targetId, Guid currentId = default,
        HistoryMaterializedState? currentState = null, bool useCache = true)
    {
        var db = _db ?? throw new InvalidOperationException("History index database is not open.");
        var targetNode = db.GetNode(targetId) ?? throw new KeyNotFoundException($"Project history node '{targetId}' was not found.");

        // L1: Rolling in-memory snapshot cache
        if (useCache && TryGetCachedState(targetId, out var cached) && cached is not null)
            return cached;

        // L2: Bidirectional patch delta via LCA if close to current state
        if (currentId != Guid.Empty && currentState is not null && currentId != targetId
            && TryBuildDeltaPath(db, currentId, targetId, out var reverseSteps, out var forwardSteps)
            && reverseSteps.Count + forwardSteps.Count <= MaxBidirectionalPatchDistance)
        {
            var working = currentState.DeepClone();
            var options = ProjectPersistenceService.Options;
            foreach (var step in reverseSteps)
            {
                var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, step.RelativePath);
                var doc = ProjectHistoryPatchCodec.ReadJsonVerified<HistoryPatchDocument>(abs, step.Sha256, options);
                ProjectHistoryPatchCodec.ApplyOps(working, doc.Reverse);
            }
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

        // L3: Reconstruct from nearest ancestor full snapshot + forward patch replay
        var state = MaterializeFromBaseSnapshot(db, targetNode);
        if (useCache) CacheState(targetId, state);
        return state;
    }

    private HistoryMaterializedState MaterializeFromBaseSnapshot(ProjectHistoryIndexDatabase db, HistoryIndexNode targetNode)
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

        // Walk up parent chain to find the nearest snapshot ancestor (fallback to base_snapshot_id).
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
            patchChain.Push(cursor);
            cursor = cursor.ParentId != Guid.Empty ? db.GetNode(cursor.ParentId) : null;
        }
        if (baseSnap is null)
            throw new InvalidDataException($"Base full snapshot for patch '{targetNode.Id}' was not found.");

        var baseAbs = ProjectHistoryPatchCodec.ResolveAbsolutePath(HistoryRoot, baseSnap.RelativePath);
        var baseDoc = ProjectHistoryPatchCodec.ReadJsonVerified<HistorySnapshotDocument>(baseAbs, baseSnap.Sha256, options);
        var working = HistoryMaterializedState.FromSnapshot(baseDoc);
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
        if (_db is null) return new();
        var all = _db.GetAllNodes();
        var byId = all.ToDictionary(n => n.Id);
        var children = all.ToDictionary(n => n.Id, _ => new List<Guid>());
        foreach (var node in all)
        {
            if (node.ParentId != Guid.Empty && children.TryGetValue(node.ParentId, out var list))
                list.Add(node.Id);
        }

        var currentPath = new HashSet<Guid>();
        for (var cursor = currentId; cursor != Guid.Empty && currentPath.Add(cursor)
            && byId.TryGetValue(cursor, out var entry); cursor = entry.ParentId) { }

        var nodes = all.Select(n => new ProjectHistoryNode
        {
            SnapshotId = n.Id,
            PreviousSnapshotId = n.ParentId,
            NextSnapshotIds = children[n.Id],
            SavedAtUtc = n.SavedAtUtc == default ? default : n.SavedAtUtc.ToUniversalTime(),
            ChangeReason = n.ChangeReason,
            ChangedBy = string.IsNullOrWhiteSpace(n.ChangedByUserName) ? "Anonymous" : n.ChangedByUserName,
            ChangedByUserId = n.ChangedByUser,
            IsCurrentSnapshot = n.Id == currentId,
            NodeKind = n.Kind,
            RpcOperation = n.RpcOperation,
            SnapshotReason = n.SnapshotReason,
            ResourceCount = n.ResourceCount
        }).OrderByDescending(x => x.SavedAtUtc == default ? DateTime.MaxValue : x.SavedAtUtc)
            .ThenByDescending(x => x.SnapshotId.ToString())
            .ToList();

        return new()
        {
            History = new()
            {
                State = new()
                {
                    CurrentSnapshotId = currentId,
                    CanUndo = Previous(currentId) != Guid.Empty,
                    CanRedo = Next(currentId) != Guid.Empty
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
    public const int FullSnapshotPatchThreshold = ProjectHistoryService.FullSnapshotPatchThreshold;
    public static readonly TimeSpan FullSnapshotTimeThreshold = ProjectHistoryService.FullSnapshotTimeThreshold;
    public const int DefaultMemorySnapshotCacheCapacity = ProjectHistoryService.DefaultMemorySnapshotCacheCapacity;
    public const int MaxMemorySnapshotCacheCapacity = ProjectHistoryService.MaxMemorySnapshotCacheCapacity;

    public static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadForRender(
        string projectPath, ProjectJSONStructure project, JsonSerializerOptions options, string source = "timeline")
    {
        if (string.Equals(source, "timeline", StringComparison.OrdinalIgnoreCase))
            return ProjectSnapshotStore.ReadForRender(projectPath, project, options, "timeline");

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
                if (!Guid.TryParse(source["snapshot:".Length..], out var nodeId) || nodeId == Guid.Empty)
                    throw new ArgumentException("timelineSource requires a valid snapshot ID after 'snapshot:'.");
                if (history.GetNode(nodeId) is null)
                    throw new DirectoryNotFoundException($"Project snapshot '{nodeId}' was not found.");
                var state = history.MaterializeState(nodeId, useCache: false);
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

            if (history.GetNode(pointer.NodeId) is null)
                throw new DirectoryNotFoundException($"Project snapshot '{pointer.NodeId}' was not found.");
            var latestState = history.MaterializeState(pointer.NodeId, useCache: false);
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
        var currentId = project.LastSnapshotID;
        var currentPath = new HashSet<Guid>();
        for (var c = currentId; c != Guid.Empty && currentPath.Add(c) && mapping.TryGetValue(c, out var e); c = e.Previous) { }
        var nodes = mapping.Select(x =>
        {
            records.TryGetValue(x.Key, out var m);
            return new ProjectHistoryNode
            {
                SnapshotId = x.Key,
                PreviousSnapshotId = x.Value.Previous,
                NextSnapshotIds = [.. x.Value.Next],
                SavedAtUtc = m is null || m.SavedAt == default ? default : m.SavedAt.ToUniversalTime(),
                ChangeReason = m?.ChangeReason ?? "",
                ChangedBy = string.IsNullOrWhiteSpace(m?.ChangedByUserDisplayName) ? "Anonymous" : m.ChangedByUserDisplayName,
                ChangedByUserId = m?.ChangedByUser ?? Guid.Empty,
                IsCurrentSnapshot = x.Key == currentId,
                NodeKind = HistoryNodeKinds.Snapshot,
                SnapshotReason = HistorySnapshotReasons.Migration
            };
        }).OrderByDescending(x => x.SavedAtUtc == default ? DateTime.MaxValue : x.SavedAtUtc)
            .ThenByDescending(x => x.SnapshotId.ToString())
            .ToList();
        return new()
        {
            History = new()
            {
                State = new()
                {
                    CurrentSnapshotId = currentId,
                    CanUndo = mapping.TryGetValue(currentId, out var cur) && cur.Previous != Guid.Empty,
                    CanRedo = mapping.TryGetValue(currentId, out var cur2) && cur2.Next.Any(records.ContainsKey)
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
}
