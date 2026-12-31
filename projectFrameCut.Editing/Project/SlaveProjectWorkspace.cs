using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed class SlaveProjectWorkspace
{
    internal sealed class SlaveHistoryNode
    {
        public required Guid Id { get; init; }
        public required Guid ParentId { get; init; }
        public List<Guid> NextIds { get; } = [];
        public Guid PreferredNextId { get; set; }
        public DateTime SavedAtUtc { get; init; }
        public DateTime SavedAtLocal { get; init; }
        public string ChangeReason { get; init; } = string.Empty;
        public string DetailedChangeReason { get; init; } = string.Empty;
        public ClipChangeOperatorKind Operator { get; init; } = ClipChangeOperatorKind.ExternalRPC;
        public string OperatorName { get; init; } = string.Empty;
        public Guid UserId { get; init; }
        public string UserName { get; init; } = string.Empty;
        public string RpcDomain { get; init; } = string.Empty;
        public string RpcOperation { get; init; } = string.Empty;
        public string SnapshotReason { get; init; } = string.Empty;
        public required ProjectJSONStructure Project { get; set; }
        public required DraftStructureJSON Draft { get; set; }
        public required List<AssetItem> Assets { get; set; }
    }

    internal sealed class SlaveLocalHistory
    {
        private const int MaxNodes = 512;
        private readonly TimeProvider _timeProvider;
        private readonly Dictionary<Guid, SlaveHistoryNode> _nodes = [];
        private readonly List<Guid> _insertionOrder = [];

        public Guid RootNodeId { get; private set; }
        public Guid BaseMainSnapshotId { get; private set; }
        public Guid CurrentNodeId { get; private set; }

        public bool CanUndo => _nodes.TryGetValue(CurrentNodeId, out var current)
            && current.ParentId != Guid.Empty
            && _nodes.ContainsKey(current.ParentId);

        public bool CanRedo => GetNextId(CurrentNodeId) != Guid.Empty;

        public SlaveLocalHistory(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public void Reset(
            ProjectJSONStructure project,
            DraftStructureJSON draft,
            List<AssetItem> assets,
            Guid baseMainSnapshotId,
            Guid userId,
            string userName)
        {
            _nodes.Clear();
            _insertionOrder.Clear();

            var now = _timeProvider.GetUtcNow();
            var rootId = baseMainSnapshotId != Guid.Empty ? baseMainSnapshotId : Guid.CreateVersion7(now);
            var clonedProject = Clone(project);
            var clonedDraft = Clone(draft);
            var clonedAssets = Clone(assets);
            clonedDraft.SnapshotID = rootId;

            var root = new SlaveHistoryNode
            {
                Id = rootId,
                ParentId = Guid.Empty,
                SavedAtUtc = now.UtcDateTime,
                SavedAtLocal = now.LocalDateTime,
                ChangeReason = "Branch Base",
                DetailedChangeReason = baseMainSnapshotId != Guid.Empty ? $"Branched from {baseMainSnapshotId:D}" : "Branched from Main",
                Operator = ClipChangeOperatorKind.ExternalRPC,
                OperatorName = userName,
                UserId = userId,
                UserName = userName,
                RpcDomain = HistoryDomains.Timeline,
                RpcOperation = "ForkSlaveProfile",
                SnapshotReason = HistorySnapshotReasons.Initial,
                Project = clonedProject,
                Draft = clonedDraft,
                Assets = clonedAssets,
            };

            _nodes[rootId] = root;
            _insertionOrder.Add(rootId);
            RootNodeId = rootId;
            BaseMainSnapshotId = baseMainSnapshotId;
            CurrentNodeId = rootId;
        }

        public SlaveHistoryNode Commit(
            ProjectJSONStructure project,
            DraftStructureJSON draft,
            List<AssetItem> assets,
            EditingChange? change,
            Guid defaultUserId,
            string defaultUserName,
            string rpcDomain,
            string rpcOperation)
        {
            var now = _timeProvider.GetUtcNow();
            var id = Guid.CreateVersion7(now);
            var parentId = CurrentNodeId;

            var userId = change is { UserId: var uid } && uid != Guid.Empty ? uid : defaultUserId;
            var userName = !string.IsNullOrWhiteSpace(change?.UserName) ? change.UserName : defaultUserName;
            var opName = !string.IsNullOrWhiteSpace(change?.OperatorName) ? change.OperatorName : defaultUserName;
            var op = change is not null ? (ClipChangeOperatorKind)change.Operator : ClipChangeOperatorKind.ExternalRPC;
            var reason = !string.IsNullOrWhiteSpace(change?.ChangeReason) ? change.ChangeReason : rpcOperation;
            var detail = change?.Detail ?? string.Empty;

            var clonedProject = Clone(project);
            var clonedDraft = Clone(draft);
            var clonedAssets = Clone(assets);
            clonedDraft.SnapshotID = id;
            clonedDraft.PreviousSnapshot = parentId;
            clonedDraft.SavedAt = now.LocalDateTime;
            clonedDraft.ChangeReason = reason;
            clonedDraft.DetailedChangeReason = detail;
            clonedDraft.Operator = op;
            clonedDraft.OperatorDetailName = opName;
            clonedDraft.ChangedByUser = userId;
            clonedDraft.ChangedByUserDisplayName = userName;

            var node = new SlaveHistoryNode
            {
                Id = id,
                ParentId = parentId,
                SavedAtUtc = now.UtcDateTime,
                SavedAtLocal = now.LocalDateTime,
                ChangeReason = reason,
                DetailedChangeReason = detail,
                Operator = op,
                OperatorName = opName,
                UserId = userId,
                UserName = userName,
                RpcDomain = rpcDomain,
                RpcOperation = rpcOperation,
                Project = clonedProject,
                Draft = clonedDraft,
                Assets = clonedAssets,
            };

            if (_nodes.TryGetValue(parentId, out var parent))
            {
                parent.NextIds.Add(id);
                parent.PreferredNextId = id;
            }

            _nodes[id] = node;
            _insertionOrder.Add(id);
            CurrentNodeId = id;
            TrimIfNeeded();
            return node;
        }

        public void UpdateCurrentDraft(DraftStructureJSON draft)
        {
            if (_nodes.TryGetValue(CurrentNodeId, out var current))
            {
                var cloned = Clone(draft);
                cloned.SnapshotID = current.Id;
                current.Draft = cloned;
            }
        }

        public SlaveHistoryNode? Navigate(EditingOperation operation, Guid snapshotId)
        {
            Guid? targetId = operation switch
            {
                EditingOperation.Undo => _nodes.TryGetValue(CurrentNodeId, out var cur) && cur.ParentId != Guid.Empty && _nodes.ContainsKey(cur.ParentId)
                    ? cur.ParentId : null,
                EditingOperation.Redo => GetNextId(CurrentNodeId) is var next && next != Guid.Empty ? next : null,
                EditingOperation.RestoreSnapshot => snapshotId,
                _ => null
            };

            if (targetId is not { } id || id == CurrentNodeId)
                return null;
            if (!_nodes.TryGetValue(id, out var target))
                throw new KeyNotFoundException($"Slave history snapshot '{id}' was not found.");

            // Remember redo direction when moving backward/forward along parent-child edges.
            if (operation == EditingOperation.Undo && _nodes.TryGetValue(id, out var parentNode))
                parentNode.PreferredNextId = CurrentNodeId;

            CurrentNodeId = id;
            return target;
        }

        public List<SlaveHistoryNode> GetPathFromRootToCurrent()
        {
            var path = new List<SlaveHistoryNode>();
            var visited = new HashSet<Guid>();
            var cursor = CurrentNodeId;
            while (cursor != Guid.Empty && visited.Add(cursor) && _nodes.TryGetValue(cursor, out var node))
            {
                path.Add(node);
                cursor = node.ParentId;
            }
            path.Reverse();
            return path;
        }

        public HistoryGraphResponse GetGraph()
        {
            var currentPath = GetPathFromRootToCurrent().Select(n => n.Id).ToHashSet();
            var nodes = new List<ProjectHistoryNode>(_nodes.Count);
            var edges = new List<HistoryGraphLink>(_nodes.Count);

            foreach (var node in _nodes.Values.OrderByDescending(n => n.SavedAtUtc))
            {
                nodes.Add(new ProjectHistoryNode
                {
                    SnapshotId = node.Id,
                    PreviousSnapshotId = node.ParentId,
                    NextSnapshotIds = [.. node.NextIds],
                    SavedAtUtc = node.SavedAtUtc,
                    ChangeReason = node.ChangeReason,
                    DetailedChangeReason = node.DetailedChangeReason,
                    ChangedBy = node.UserName,
                    ChangedByUserId = node.UserId,
                    IsCurrentSnapshot = node.Id == CurrentNodeId,
                    NodeKind = node.Id == RootNodeId ? HistoryNodeKinds.Snapshot : HistoryNodeKinds.Patch,
                    RpcDomain = node.RpcDomain,
                    RpcOperation = node.RpcOperation,
                    SnapshotReason = node.SnapshotReason,
                });

                if (node.ParentId != Guid.Empty && _nodes.ContainsKey(node.ParentId))
                {
                    edges.Add(new HistoryGraphLink
                    {
                        From = node.ParentId,
                        To = node.Id,
                        IsCurrentPath = currentPath.Contains(node.ParentId) && currentPath.Contains(node.Id),
                    });
                }
            }

            return new HistoryGraphResponse
            {
                History = new ProjectHistory
                {
                    State = new ProjectHistoryState
                    {
                        CurrentSnapshotId = CurrentNodeId,
                        CanUndo = CanUndo,
                        CanRedo = CanRedo,
                    },
                    Nodes = nodes,
                },
                Edges = edges,
            };
        }

        private Guid GetNextId(Guid id)
        {
            if (!_nodes.TryGetValue(id, out var node) || node.NextIds.Count == 0)
                return Guid.Empty;
            if (node.PreferredNextId != Guid.Empty && _nodes.ContainsKey(node.PreferredNextId))
                return node.PreferredNextId;
            for (int i = node.NextIds.Count - 1; i >= 0; i--)
            {
                if (_nodes.ContainsKey(node.NextIds[i]))
                    return node.NextIds[i];
            }
            return Guid.Empty;
        }

        private void TrimIfNeeded()
        {
            if (_nodes.Count <= MaxNodes) return;
            var protectedIds = GetPathFromRootToCurrent().Select(n => n.Id).ToHashSet();
            protectedIds.Add(RootNodeId);
            for (int i = 0; i < _insertionOrder.Count && _nodes.Count > MaxNodes; i++)
            {
                var candidate = _insertionOrder[i];
                if (protectedIds.Contains(candidate)) continue;
                if (_nodes.Remove(candidate, out var removed) && _nodes.TryGetValue(removed.ParentId, out var parent))
                    parent.NextIds.Remove(candidate);
            }
        }
    }

    public Guid SessionId { get; }
    public Guid UserId { get; }
    public string DisplayName { get; set; }
    public ProjectJSONStructure Project { get; set; }
    public DraftStructureJSON Draft { get; set; }
    public List<AssetItem> Assets { get; set; }
    public List<AssetPathEntry> GlobalAssets { get; set; }
    public uint? RenderDuration { get; set; }
    public (ProjectJSONStructure Project, DraftStructureJSON Draft, List<AssetItem> Assets)? Preview { get; set; }
    public uint? PreviewDuration { get; set; }
    public RenderProjectStateResponse? RenderState { get; set; }
    public long Revision { get; private set; }
    public long ContentRevision { get; private set; }
    public long LastContentRevision { get; private set; }
    public bool ShadowEditEnabled { get; set; }
    public bool HasShadowEdits { get; set; }
    public SlaveLocalHistory History { get; }

    public SlaveProjectWorkspace(
        EditingSessionRegistry.SessionRecord session,
        ProjectJSONStructure mainProject,
        DraftStructureJSON mainDraft,
        List<AssetItem> mainAssets,
        List<AssetPathEntry> mainGlobalAssets,
        uint? mainRenderDuration,
        long initialRevision,
        TimeProvider timeProvider)
    {
        SessionId = session.SessionId;
        UserId = session.UserId;
        DisplayName = session.DisplayName;
        Project = Clone(mainProject);
        Draft = Clone(mainDraft);
        Assets = Clone(mainAssets);
        GlobalAssets = [.. mainGlobalAssets];
        RenderDuration = mainRenderDuration;
        Revision = Math.Max(1, initialRevision);
        ContentRevision = Revision;
        LastContentRevision = Revision;
        History = new SlaveLocalHistory(timeProvider);
        History.Reset(Project, Draft, Assets, mainDraft.SnapshotID, UserId, DisplayName);
        Draft.SnapshotID = History.CurrentNodeId;
    }

    public void Advance(bool contentChanged = true)
    {
        Revision++;
        if (contentChanged)
        {
            ContentRevision++;
            LastContentRevision = Revision;
        }
        RenderState = null;
    }

    public void CommitLocalChange(
        ProjectJSONStructure project,
        DraftStructureJSON draft,
        List<AssetItem> assets,
        List<AssetPathEntry> globalAssets,
        uint? renderDuration,
        EditingChange? change,
        string rpcDomain,
        string rpcOperation,
        bool touchedShadowClips)
    {
        Project = project;
        Draft = draft;
        Assets = assets;
        GlobalAssets = globalAssets;
        RenderDuration = renderDuration;
        Preview = null;
        PreviewDuration = null;

        var node = History.Commit(Project, Draft, Assets, change, UserId, DisplayName, rpcDomain, rpcOperation);
        Draft.SnapshotID = node.Id;
        Draft.PreviousSnapshot = node.ParentId;
        Draft.SavedAt = node.SavedAtLocal;
        Draft.ChangeReason = node.ChangeReason;
        Draft.DetailedChangeReason = node.DetailedChangeReason;
        Draft.Operator = node.Operator;
        Draft.OperatorDetailName = node.OperatorName;
        Draft.ChangedByUser = node.UserId;
        Draft.ChangedByUserDisplayName = node.UserName;
        Project.LastSnapshotID = node.Id;
        if (touchedShadowClips) HasShadowEdits = true;
        Advance(contentChanged: true);
    }

    public bool Navigate(EditingOperation operation, Guid snapshotId)
    {
        var target = History.Navigate(operation, snapshotId);
        if (target is null) return false;
        Project = Clone(target.Project);
        Draft = Clone(target.Draft);
        Assets = Clone(target.Assets);
        Project.LastSnapshotID = target.Id;
        Preview = null;
        PreviewDuration = null;
        Advance(contentChanged: true);
        return true;
    }

    public void RefreshFromMain(
        ProjectJSONStructure mainProject,
        DraftStructureJSON mainDraft,
        List<AssetItem> mainAssets,
        List<AssetPathEntry> mainGlobalAssets,
        uint? mainRenderDuration,
        IReadOnlySet<Guid> preservedLockedClipIds,
        long minRevision)
    {
        var freshProject = Clone(mainProject);
        var freshDraft = Clone(mainDraft);
        var freshAssets = Clone(mainAssets);

        if (preservedLockedClipIds.Count > 0)
            freshDraft = ClipLockManager.MergeClipSubset(freshDraft, Draft, preservedLockedClipIds);

        Project = freshProject;
        Draft = freshDraft;
        Assets = freshAssets;
        GlobalAssets = [.. mainGlobalAssets];
        RenderDuration = mainRenderDuration;
        Preview = null;
        PreviewDuration = null;
        RenderState = null;
        HasShadowEdits = false;

        History.Reset(Project, Draft, Assets, mainDraft.SnapshotID, UserId, DisplayName);
        Draft.SnapshotID = History.CurrentNodeId;
        Project.LastSnapshotID = History.CurrentNodeId;

        Revision = Math.Max(Revision + 1, minRevision);
        ContentRevision = Math.Max(ContentRevision + 1, Revision);
        LastContentRevision = Revision;
    }

    public bool SyncClipsFromMain(DraftStructureJSON mainDraft, IReadOnlySet<Guid> clipIds)
    {
        if (clipIds.Count == 0) return false;
        var merged = ClipLockManager.MergeClipSubset(Draft, mainDraft, clipIds);
        Draft = merged;
        Preview = null;
        PreviewDuration = null;
        History.UpdateCurrentDraft(Draft);
        Advance(contentChanged: true);
        return true;
    }

    private static T Clone<T>(T value) => Decode<T>(Encode(value));
}
