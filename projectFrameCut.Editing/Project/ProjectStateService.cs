using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService(string? expectedRoot, AssetLibraryService? assetLibrary = null,
    ProjectOpenLock? hostLock = null, bool restrictedFiles = false,
    EditingSessionRegistry? sessions = null, TimeSpan? disconnectLockGracePeriod = null,
    ProjectResourceService? resources = null, TimeProvider? timeProvider = null)
{
    private ProjectOpenLock? _projectLock;
    private readonly bool _restrictedFiles = restrictedFiles;
    private readonly AssetLibraryService? _assetLibrary = assetLibrary;
    private readonly ProjectResourceService? _resources = resources;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal EditingSessionRegistry Sessions { get; } = sessions ?? new();
    internal ClipLockManager ClipLocks { get; } = new();
    internal TimeSpan DisconnectLockGracePeriod { get; set; } = disconnectLockGracePeriod ?? TimeSpan.FromSeconds(120);

    internal IReadOnlyList<AssetItem> Assets => _assets;
    internal string? ProjectRoot => _storage?.Root;
    internal ProjectHistoryService? History => _history;
    internal bool IsHistoryMigrationRunning { get { lock (_migrationGate) return _migrationStatus.IsRunning; } }

    private ProjectPersistenceService? _storage;
    private ProjectHistoryService? _history;
    private int _historyCacheCapacity = ProjectHistoryService.DefaultMemorySnapshotCacheCapacity;
    private ProjectJSONStructure _project = null!;
    private DraftStructureJSON _draft = null!;
    private List<AssetItem> _assets = [];
    private List<AssetPathEntry> _globalAssets = [];
    private List<ResourceHistoryEntry> _lastResources = [];
    private long _lastResourceRevision;
    private Guid _lastCommittedNodeId;
    private HistoryMaterializedState? _lastCommittedState;
    private (ProjectJSONStructure Project, DraftStructureJSON Draft, List<AssetItem> Assets)? _preview;
    private uint? _renderDuration;
    private uint? _previewDuration;
    private CurrentSnapshotRecord? _current;
    private Guid _sessionId;
    private long _revision;
    private long _contentRevision;
    private long _lastContentRevision;
    private long _lockRevision;
    private bool _resumedSession;
    private bool _readOnly;
    private bool _dirty;
    private bool _lastApplySuppressedSnapshot;
    private bool _needsHistoryMigration;
    private int _legacySlotCount;
    private readonly Lock _migrationGate = new();
    private HistoryMigrationStatus _migrationStatus = new();
    private CancellationTokenSource? _migrationCts;
    private Task? _migrationTask;
    private CancellationTokenSource? _scheduledSave;
    private CancellationTokenSource? _scheduledAutoSave;
    private EditingChange? _pendingChange;
    private string _pendingRpcDomain = HistoryDomains.Timeline;
    private string _pendingRpcOperation = "ApplyDraftState";
    private string _pendingRpcParams = "";
    private RenderProjectStateResponse? _renderState;
    private BatchCheckpoint? _batch;
    private readonly Dictionary<Guid, SlaveProjectWorkspace> _slaveWorkspaces = [];

    internal bool IsShadowEditEnabled(Guid sessionId)
        => _slaveWorkspaces.TryGetValue(sessionId, out var ws) && ws.ShadowEditEnabled;

    internal ProjectJSONStructure GetEffectiveProject(EditingSessionRegistry.SessionRecord? caller)
        => caller is { Role: EditingSessionRole.Slave } ? GetOrCreateSlaveWorkspace(caller).Project : _project;

    internal long GetEffectiveRevision(EditingSessionRegistry.SessionRecord? caller)
        => caller is { Role: EditingSessionRole.Slave } ? GetOrCreateSlaveWorkspace(caller).Revision : _revision;

    private SlaveProjectWorkspace GetOrCreateSlaveWorkspace(EditingSessionRegistry.SessionRecord caller)
    {
        if (_slaveWorkspaces.TryGetValue(caller.SessionId, out var existing))
        {
            existing.DisplayName = caller.DisplayName;
            return existing;
        }
        var created = new SlaveProjectWorkspace(caller, _project, _draft, _assets, _globalAssets, _renderDuration, _revision, _timeProvider);
        _slaveWorkspaces[caller.SessionId] = created;
        return created;
    }

    private sealed record BatchCheckpoint(Guid Id, ProjectJSONStructure Project, DraftStructureJSON Draft,
        List<AssetItem> Assets, List<ResourceHistoryEntry> Resources, long ResourceRevision,
        CurrentSnapshotRecord? Pointer, bool Dirty, uint? RenderDuration, Guid LastCommittedNodeId,
        HistoryMaterializedState? LastCommittedState);

    internal async Task<OpenEditingProjectResponse> OpenAsync(OpenEditingProjectRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProjectRoot);
        var root = ProjectOpenLock.Canonicalize(request.ProjectRoot);
        if (expectedRoot is not null && !string.Equals(root, expectedRoot, ProjectOpenLock.PathComparison))
            throw new UnauthorizedAccessException("The editing worker is bound to a different project.");

        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The project directory was not found.");
        var acquired = _projectLock?.Protects(root) != true && hostLock?.Protects(root) != true
            ? ProjectOpenLock.Acquire(root) : null;
        try { return await OpenCoreAsync(root, request, acquired).ConfigureAwait(false); }
        catch
        {
            if (ReferenceEquals(_projectLock, acquired) && acquired is not null) Close();
            else acquired?.Dispose();
            throw;
        }
    }

    private async Task<OpenEditingProjectResponse> OpenCoreAsync(string root, OpenEditingProjectRequest request, ProjectOpenLock? acquired)
    {
        if (request.HistoryMemoryCacheCapacity is { } requestedCap)
        {
            if (requestedCap < 0 || requestedCap > ProjectHistoryService.MaxMemorySnapshotCacheCapacity)
                throw new ArgumentOutOfRangeException(nameof(request.HistoryMemoryCacheCapacity),
                    $"History memory cache capacity must be between 0 and {ProjectHistoryService.MaxMemorySnapshotCacheCapacity}.");
            _historyCacheCapacity = requestedCap;
        }

        var storage = new ProjectPersistenceService(root);
        var (needsMigration, legacySlotCount) = ProjectHistoryMigration.DetectLegacy(root);
        if (needsMigration && !request.ReadOnly && !request.DeferHistoryMigration)
        {
            await ProjectHistoryMigration.MigrateAsync(root, _resources).ConfigureAwait(false);
            needsMigration = false;
            legacySlotCount = 0;
        }

        var project = storage.ReadProject();
        if (project.ProjectUniqueId == Guid.Empty && !request.ReadOnly)
            project.ProjectUniqueId = _storage?.Root == root && _project.ProjectUniqueId != Guid.Empty ? _project.ProjectUniqueId : Guid.NewGuid();

        var history = new ProjectHistoryService(storage, _timeProvider, _historyCacheCapacity);
        history.OpenOrCreate(readOnly: request.ReadOnly || needsMigration, preferredCurrentId: project.LastSnapshotID);

        var hasIndex = history.HasDatabase;
        var sqlPointers = hasIndex ? history.ReadPointers() : [];
        var legacyInvalid = false;
        var legacyPointers = hasIndex ? [] : storage.ReadPointers(out legacyInvalid);
        var invalidPointers = !hasIndex && legacyInvalid;
        var latestPointerDirty = hasIndex ? sqlPointers.FirstOrDefault()?.IsDirty == true : legacyPointers.FirstOrDefault()?.IsDirty == true;

        var saved = storage.TryReadTimeline(root);
        var needsRecovery = invalidPointers || !project.NormallyExited || latestPointerDirty || saved is null;
        var latest = default((DraftStructureJSON Draft, List<AssetItem> Assets)?);
        Guid recoveredId = Guid.Empty;
        string? recoveredSlotName = null;
        bool needsChoice = false;

        if (needsRecovery || request.ConfirmRecovery)
        {
            if (hasIndex)
            {
                foreach (var pointer in sqlPointers)
                {
                    if (!history.Exists(pointer.NodeId)) continue;
                    try
                    {
                        var st = history.MaterializeState(pointer.NodeId, projectOverride: project);
                        latest = (st.Timeline, st.Assets);
                        recoveredId = pointer.NodeId;
                        break;
                    }
                    catch (Exception ex) { Logger.Log(ex, $"Recover history node {pointer.NodeId}"); }
                }
                needsChoice = needsRecovery && latest is null;
                if (latest is null)
                {
                    foreach (var id in history.NewestFirst)
                    {
                        try
                        {
                            var st = history.MaterializeState(id);
                            latest = (st.Timeline, st.Assets);
                            recoveredId = id;
                            break;
                        }
                        catch (Exception ex) { Logger.Log(ex, $"Recover fallback history node {id}"); }
                    }
                }
            }
            else
            {
                foreach (var pointer in legacyPointers)
                {
                    var path = Path.Combine(storage.SlotsRoot, pointer.SlotName);
                    latest = storage.TryReadTimeline(path, pointer.SnapshotID);
                    if (latest is null) continue;
                    recoveredId = pointer.SnapshotID;
                    recoveredSlotName = pointer.SlotName;
                    break;
                }
                needsChoice = needsRecovery && latest is null;
                if (latest is null && Directory.Exists(storage.SlotsRoot))
                {
                    foreach (var slotDir in Directory.EnumerateDirectories(storage.SlotsRoot, "slot_*"))
                    {
                        var meta = ProjectSnapshotStore.TryReadMetadata(slotDir, Options);
                        if (meta is null || meta.SnapshotID == Guid.Empty) continue;
                        latest = storage.TryReadTimeline(slotDir, meta.SnapshotID);
                        if (latest is null) continue;
                        recoveredId = meta.SnapshotID;
                        recoveredSlotName = Path.GetFileName(slotDir);
                        break;
                    }
                }
            }
        }

        var selected = needsRecovery ? latest ?? saved : saved;
        if (request.ConfirmRecovery)
        {
            if (request.UseSavedTimeline)
            {
                selected = saved;
                recoveredId = Guid.Empty;
                recoveredSlotName = null;
            }
            else if (hasIndex)
            {
                var st = history.MaterializeState(request.RecoverySnapshotId, projectOverride: project);
                selected = (st.Timeline, st.Assets);
                recoveredId = request.RecoverySnapshotId;
            }
            else
            {
                var slotPath = storage.SlotPath(request.RecoverySnapshotId);
                selected = storage.ReadTimeline(slotPath, request.RecoverySnapshotId);
                recoveredId = request.RecoverySnapshotId;
                recoveredSlotName = Path.GetFileName(slotPath);
            }
        }

        var (draft, assets) = selected ?? throw new InvalidDataException("No readable project timeline was found.");
        bool migratedEmptySources = EmptySourceMigration.MigrateDraft(draft, project) > 0;
        var retainedLock = acquired ?? (_projectLock?.Protects(root) == true ? _projectLock : null);
        if (ReferenceEquals(_projectLock, retainedLock)) _projectLock = null;
        Close();
        _projectLock = retainedLock;
        _storage = storage;
        _history = history;
        _project = project;
        _draft = draft;
        _assets = assets;
        _readOnly = request.ReadOnly;
        _dirty = needsRecovery || request.ConfirmRecovery || migratedEmptySources;
        _needsHistoryMigration = needsMigration && !request.ReadOnly;
        _legacySlotCount = legacySlotCount;
        lock (_migrationGate)
        {
            _migrationStatus = _needsHistoryMigration
                ? new HistoryMigrationStatus { Phase = "idle", TotalSlots = legacySlotCount }
                : new HistoryMigrationStatus { Phase = "completed", IsCompleted = true, Progress = 1.0 };
        }
        _sessionId = request.ResumeSessionId != Guid.Empty ? request.ResumeSessionId : Guid.NewGuid();
        _revision = request.ResumeSessionId != Guid.Empty && request.ResumeRevision > 0 ? request.ResumeRevision : 1;
        _contentRevision = _revision;
        _lastContentRevision = _revision;
        _lockRevision = 1;
        _resumedSession = request.ResumeSessionId != Guid.Empty;
        var slotName = recoveredSlotName ?? (draft.SnapshotID != Guid.Empty ? $"slot_{draft.SnapshotID}" : "");
        _current = draft.SnapshotID == Guid.Empty ? null : ProjectSnapshotStore.CreateRecord(draft, slotName, _dirty);
        _project.LastSnapshotID = draft.SnapshotID;
        if (recoveredId != Guid.Empty) draft.ProjectSettings?.ApplyTo(_project);

        if (_resources is not null && !needsMigration)
        {
            _resources.BindProject(root, _readOnly, FlushPendingSaveIfNeededAsync, CommitResourceHistoryAsync);
            if (!_readOnly)
            {
                try
                {
                    var captured = await _resources.CaptureProjectSnapshotAsync().ConfigureAwait(false);
                    _lastResources = captured.Resources;
                    _lastResourceRevision = captured.Revision;
                }
                catch (Exception ex) { Logger.Log(ex, "Capture project resource library snapshot on open"); }
            }
        }

        if (hasIndex && draft.SnapshotID != Guid.Empty && history.Exists(draft.SnapshotID))
        {
            _lastCommittedNodeId = draft.SnapshotID;
            _lastCommittedState = BuildCurrentMaterializedState();
            history.CacheState(draft.SnapshotID, _lastCommittedState);
        }
        else if (hasIndex && history.ReadPointers(1).FirstOrDefault() is { } headPtr && history.Exists(headPtr.NodeId))
        {
            _lastCommittedNodeId = headPtr.NodeId;
            _lastCommittedState = BuildCurrentMaterializedState();
        }
        else
        {
            _lastCommittedNodeId = Guid.Empty;
            _lastCommittedState = null;
        }

        if (!_readOnly && (!needsChoice || request.ConfirmRecovery))
        {
            storage.MigrateLegacyProjectFile();
            if (_dirty && recoveredId != Guid.Empty && hasIndex)
                history.RecordPointer(draft.SnapshotID, true);
            else if (_dirty && recoveredSlotName is not null && !hasIndex)
                _current = await storage.WritePointerAsync(draft, recoveredSlotName, true).ConfigureAwait(false);
        }

        EditingProjectState? Candidate((DraftStructureJSON Draft, List<AssetItem> Assets)? value) => value is { } candidate
            ? new() { TimelineJson = Encode(candidate.Draft), AssetsJson = Encode(candidate.Assets) } : null;
        return new()
        {
            State = GetState(), SavedTimeline = needsChoice ? Candidate(saved) : null, LatestSnapshot = needsChoice ? Candidate(latest) : null,
            NeedsRecoveryChoice = needsChoice && !request.ConfirmRecovery, Recovered = _dirty,
            NeedsHistoryMigration = _needsHistoryMigration, LegacySlotCount = _legacySlotCount
        };
    }

    internal HistoryMigrationStatus GetHistoryMigrationStatus()
    {
        lock (_migrationGate)
        {
            return new()
            {
                Phase = _migrationStatus.Phase,
                TotalSlots = _migrationStatus.TotalSlots,
                CompletedSlots = _migrationStatus.CompletedSlots,
                VerifiedSlots = _migrationStatus.VerifiedSlots,
                SkippedCorruptCount = _migrationStatus.SkippedCorruptCount,
                CurrentSnapshotId = _migrationStatus.CurrentSnapshotId,
                Progress = _migrationStatus.Progress,
                Message = _migrationStatus.Message,
                TempBackupPath = _migrationStatus.TempBackupPath,
                ErrorMessage = _migrationStatus.ErrorMessage,
                IsRunning = _migrationStatus.IsRunning,
                IsCompleted = _migrationStatus.IsCompleted
            };
        }
    }

    internal Task<HistoryMigrationStatus> StartHistoryMigrationAsync(EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireWritable();
        RequireMaster(caller ?? Sessions.DefaultOwner, "migrate project history");
        lock (_migrationGate)
        {
            if (_migrationStatus.IsRunning || !_needsHistoryMigration)
                return Task.FromResult(GetHistoryMigrationStatus());
            _migrationCts = new CancellationTokenSource();
            var ct = _migrationCts.Token;
            var root = _storage!.Root;
            _migrationStatus = new HistoryMigrationStatus
            {
                Phase = "scanning", IsRunning = true, TotalSlots = _legacySlotCount, Message = "Starting history migration..."
            };
            _migrationTask = Task.Run(async () =>
            {
                try
                {
                    var progress = new Progress<HistoryMigrationStatus>(update =>
                    {
                        lock (_migrationGate) _migrationStatus = update;
                    });
                    var finalStatus = await ProjectHistoryMigration.MigrateAsync(root, _resources, progress, ct).ConfigureAwait(false);
                    await Gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (_storage is not null && string.Equals(_storage.Root, root, ProjectOpenLock.PathComparison))
                        {
                            var history = new ProjectHistoryService(_storage, _timeProvider, _historyCacheCapacity);
                            history.OpenOrCreate(readOnly: _readOnly, preferredCurrentId: _project.LastSnapshotID);
                            _history = history;
                            _needsHistoryMigration = false;
                            _legacySlotCount = 0;
                            if (_resources is not null)
                            {
                                _resources.BindProject(root, _readOnly, FlushPendingSaveIfNeededAsync, CommitResourceHistoryAsync);
                                var captured = await _resources.CaptureProjectSnapshotAsync().ConfigureAwait(false);
                                _lastResources = captured.Resources;
                                _lastResourceRevision = captured.Revision;
                            }
                            if (_draft.SnapshotID != Guid.Empty && history.Exists(_draft.SnapshotID))
                            {
                                _lastCommittedNodeId = _draft.SnapshotID;
                                _lastCommittedState = BuildCurrentMaterializedState();
                                history.CacheState(_draft.SnapshotID, _lastCommittedState);
                            }
                            else if (history.ReadPointers(1).FirstOrDefault() is { } headPtr && history.Exists(headPtr.NodeId))
                            {
                                _lastCommittedNodeId = headPtr.NodeId;
                                _lastCommittedState = BuildCurrentMaterializedState();
                            }
                        }
                    }
                    finally { Gate.Release(); }
                    lock (_migrationGate) _migrationStatus = finalStatus;
                }
                catch (OperationCanceledException)
                {
                    lock (_migrationGate)
                    {
                        _migrationStatus = new HistoryMigrationStatus
                        {
                            Phase = "canceled", IsRunning = false, IsCompleted = false,
                            TotalSlots = _legacySlotCount, Message = "History migration canceled."
                        };
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Project history migration failed");
                    lock (_migrationGate)
                    {
                        _migrationStatus = new HistoryMigrationStatus
                        {
                            Phase = "failed", IsRunning = false, IsCompleted = false,
                            TotalSlots = _legacySlotCount, ErrorMessage = ex.Message, Message = $"History migration failed: {ex.Message}"
                        };
                    }
                }
            });
            return Task.FromResult(GetHistoryMigrationStatus());
        }
    }

    internal HistoryMigrationStatus CancelHistoryMigration(EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireMaster(caller ?? Sessions.DefaultOwner, "cancel project history migration");
        lock (_migrationGate)
        {
            _migrationCts?.Cancel();
            return GetHistoryMigrationStatus();
        }
    }

    internal void ConfigureHistoryCache(ConfigureHistoryCacheRequest request, EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireMaster(caller ?? Sessions.DefaultOwner, "configure history cache");
        if (request.Capacity < 0 || request.Capacity > ProjectHistoryService.MaxMemorySnapshotCacheCapacity)
            throw new ArgumentOutOfRangeException(nameof(request.Capacity),
                $"History memory cache capacity must be between 0 and {ProjectHistoryService.MaxMemorySnapshotCacheCapacity}.");
        _historyCacheCapacity = request.Capacity;
        _history?.SetMemoryCacheCapacity(request.Capacity);
    }

    internal void Close()
    {
        CancelScheduledSave();
        lock (_migrationGate)
        {
            _migrationCts?.Cancel();
            _migrationCts?.Dispose();
            _migrationCts = null;
            _migrationTask = null;
            _migrationStatus = new();
        }
        _resources?.BindProject(null, true, null, null);
        _history?.ClearMemoryCache();
        _history?.ReleaseDatabase();
        Sessions.CancelAllTimers();
        ClipLocks.Clear();
        _slaveWorkspaces.Clear();
        _projectAssetUploads.Clear();
        _pendingChange = null;
        _batch = null;
        _projectEditBatch = null;
        _completedProjectEditBatch = null;
        _storage = null;
        _assets = [];
        _lastResources = [];
        _lastResourceRevision = 0;
        _lastCommittedNodeId = Guid.Empty;
        _lastCommittedState = null;
        _needsHistoryMigration = false;
        _legacySlotCount = 0;
        _preview = null;
        _renderDuration = null;
        _globalAssets = [];
        _history = null;
        _renderState = null;
        _renderMedia.Clear();
        _sessionId = Guid.Empty;
        _revision = 0;
        _contentRevision = 0;
        _lastContentRevision = 0;
        _lockRevision = 0;
        _resumedSession = false;
        _projectLock?.Dispose();
        _projectLock = null;
    }

    private void RequireProject()
    {
        if (_storage is null) throw new KeyNotFoundException("No editing project is open.");
    }

    private void RequireWritable()
    {
        RequireProject();
        if (_readOnly) throw new UnauthorizedAccessException("The project is read-only.");
    }

    private void RequireMaster(EditingSessionRegistry.SessionRecord caller, string action)
    {
        if (!caller.Role.IsMasterOrOwner())
            throw new UnauthorizedAccessException($"Only an Owner or Master session can {action}.");
    }

    internal ClipLockMutationResponse AcquireClipLocks(EditingSessionRegistry.SessionRecord caller, AcquireClipLocksRequest request)
    {
        RequireWritable();
        var locks = ClipLocks.Acquire(caller, request.ClipIds, _draft, request.Reason);
        _lockRevision++;
        if (caller.Role == EditingSessionRole.Slave)
        {
            var ws = GetOrCreateSlaveWorkspace(caller);
            var acquiredIds = request.ClipIds.Where(id => id != Guid.Empty).ToHashSet();
            ws.SyncClipsFromMain(_draft, acquiredIds);
            return new() { Locks = locks, Version = Version(caller) };
        }
        return new() { Locks = locks, Version = Version() };
    }

    internal void CheckClipLocks(EditingSessionRegistry.SessionRecord caller, CheckClipLocksRequest request)
    {
        RequireWritable();
        if (caller.Role == EditingSessionRole.Slave)
        {
            var ws = GetOrCreateSlaveWorkspace(caller);
            ClipLocks.EnsureCanMutate(caller, request.ClipIds, ws.Draft, request.Creating, allowShadowEdit: ws.ShadowEditEnabled);
            return;
        }
        ClipLocks.EnsureCanMutate(caller, request.ClipIds, _draft, request.Creating);
    }

    internal SlaveProfileStateResponse AcquireShadowEdit(EditingSessionRegistry.SessionRecord caller, AcquireShadowEditRequest request)
    {
        RequireProject();
        if (caller.Role != EditingSessionRole.Slave)
            throw new InvalidOperationException("AcquireShadowEdit is only supported for Slave sessions.");
        var ws = GetOrCreateSlaveWorkspace(caller);
        ws.ShadowEditEnabled = request.Enable;
        return new()
        {
            SessionId = caller.SessionId,
            UserId = caller.UserId,
            ShadowEditEnabled = ws.ShadowEditEnabled,
            Version = Version(caller),
        };
    }

    internal EditingProjectState SyncSlaveProfile(EditingSessionRegistry.SessionRecord caller, SyncSlaveProfileRequest request)
    {
        RequireProject();
        if (caller.Role != EditingSessionRole.Slave)
            throw new InvalidOperationException("SyncSlaveProfile is only supported for Slave sessions.");
        var ws = GetOrCreateSlaveWorkspace(caller);
        var preserved = request.PreserveLockedClips
            ? ClipLocks.HeldBy(caller.SessionId).ToHashSet()
            : new HashSet<Guid>();
        ws.RefreshFromMain(_project, _draft, _assets, _globalAssets, _renderDuration, preserved, _revision);
        if (ClipLocks.RecomputeSessionLockDirtyState(caller.SessionId, ws.Draft, _draft))
            _lockRevision++;
        return GetState(caller, changed: true);
    }

    internal async Task<ClipLockMutationResponse> ReleaseClipLocksAsync(EditingSessionRegistry.SessionRecord caller, ReleaseClipLocksRequest request)
    {
        RequireWritable();
        var (released, toRollback) = ClipLocks.Release(caller, request.ClipIds.Count == 0 ? null : request.ClipIds, request.Force, request.Rollback);
        if (released.Count > 0) _lockRevision++;

        var slaveReleasedGroups = released
            .Where(l => l.OwnerRole == EditingSessionRole.Slave)
            .GroupBy(l => l.OwnerSessionId)
            .ToList();
        var mainReleased = released.Where(l => l.OwnerRole != EditingSessionRole.Slave).ToList();
        var mainRollback = toRollback.Where(l => l.OwnerRole != EditingSessionRole.Slave).ToList();

        if (request.Rollback)
        {
            bool changed = false;
            if (mainRollback.Count > 0)
            {
                ClipLocks.ApplyBaselines(_draft, mainRollback);
                _preview = null;
                _dirty = ClipLocks.HasAnyDirtyLock || _scheduledSave is not null || _pendingChange is not null;
                Advance();
                changed = true;
            }
            foreach (var group in slaveReleasedGroups)
            {
                if (_slaveWorkspaces.TryGetValue(group.Key, out var ws))
                {
                    var remainingLocked = ClipLocks.HeldBy(group.Key).ToHashSet();
                    ws.RefreshFromMain(_project, _draft, _assets, _globalAssets, _renderDuration, remainingLocked, _revision);
                    changed = true;
                }
            }
            return new() { Locks = ClipLocks.List(), Version = Version(caller, changed), SnapshotCommitted = false };
        }

        bool snapshotCommitted = false;

        // 1. Commit any Main-owned (Master/Owner) dirty locks using existing behavior.
        var mainDirty = mainReleased.Where(l => l.Dirty).ToList();
        if (mainDirty.Count > 0)
        {
            var committingIds = mainDirty.Select(l => l.ClipId).ToHashSet();
            var combinedChange = request.Change ?? BuildLockCommitChange(mainDirty, caller);
            await CommitUnlockedClipsAsync(committingIds, combinedChange).ConfigureAwait(false);
            snapshotCommitted = true;
        }

        // 2. Merge each affected Slave's released locked clips into Main, then refresh Slave from Main.
        foreach (var group in slaveReleasedGroups)
        {
            var slaveSessionId = group.Key;
            var entries = group.ToList();
            if (!_slaveWorkspaces.TryGetValue(slaveSessionId, out var ws))
                continue;

            var slaveSession = Sessions.TryGet(slaveSessionId) ?? caller;
            var releasedIds = entries.Select(l => l.ClipId).ToHashSet();
            bool hasDiff = ClipLockManager.HasClipSubsetDiff(_draft, ws.Draft, releasedIds);

            if (hasDiff)
            {
                if (request.ReplayHistory)
                {
                    if (await ReplaySlaveHistoryToMainAsync(slaveSession, ws, releasedIds, request.Change).ConfigureAwait(false))
                        snapshotCommitted = true;
                }
                else
                {
                    _draft = ClipLockManager.MergeClipSubset(_draft, ws.Draft, releasedIds);
                    MergeNewAssetsFromSlave(ws.Assets);
                    _preview = null;
                    Advance();
                    var combinedChange = EnsureSlaveChangeAttribution(
                        request.Change ?? BuildLockCommitChange(entries, slaveSession),
                        slaveSession);
                    await CommitUnlockedClipsAsync(releasedIds, combinedChange).ConfigureAwait(false);
                    snapshotCommitted = true;
                }
            }

            // Refresh Slave's profile state from Main (discards shadow edits on unlocked clips, preserves remaining locked clips).
            var remainingLocked = ClipLocks.HeldBy(slaveSessionId).ToHashSet();
            ws.RefreshFromMain(_project, _draft, _assets, _globalAssets, _renderDuration, remainingLocked, _revision);
        }

        return new() { Locks = ClipLocks.List(), Version = Version(caller, snapshotCommitted), SnapshotCommitted = snapshotCommitted };
    }

    internal async Task<ClipLockMutationResponse> CommitAndReleaseSessionLocksAsync(Guid sessionId, EditingChange? change)
    {
        RequireProject();
        if (_readOnly)
        {
            _slaveWorkspaces.Remove(sessionId);
            if (ClipLocks.ReleaseAllForSession(sessionId, rollback: false).Count > 0) _lockRevision++;
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };
        }
        var released = ClipLocks.ReleaseAllForSession(sessionId, rollback: false);
        if (released.Count > 0) _lockRevision++;

        if (_slaveWorkspaces.Remove(sessionId, out var ws))
        {
            var releasedIds = released.Select(l => l.ClipId).ToHashSet();
            if (releasedIds.Count > 0 && ClipLockManager.HasClipSubsetDiff(_draft, ws.Draft, releasedIds))
            {
                var slaveSession = Sessions.TryGet(sessionId) ?? Sessions.DefaultOwner;
                _draft = ClipLockManager.MergeClipSubset(_draft, ws.Draft, releasedIds);
                MergeNewAssetsFromSlave(ws.Assets);
                _preview = null;
                Advance();
                var combinedChange = EnsureSlaveChangeAttribution(
                    change ?? BuildLockCommitChange(released, slaveSession),
                    slaveSession);
                await CommitUnlockedClipsAsync(releasedIds, combinedChange).ConfigureAwait(false);
                return new() { Locks = ClipLocks.List(), Version = Version(true), SnapshotCommitted = true };
            }
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };
        }

        var dirtyReleased = released.Where(l => l.Dirty).ToList();
        if (dirtyReleased.Count == 0)
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };

        var committingIds = dirtyReleased.Select(l => l.ClipId).ToHashSet();
        var mainChange = change ?? BuildLockCommitChange(dirtyReleased, Sessions.TryGet(sessionId) ?? Sessions.DefaultOwner);
        await CommitUnlockedClipsAsync(committingIds, mainChange).ConfigureAwait(false);
        return new() { Locks = ClipLocks.List(), Version = Version(true), SnapshotCommitted = true };
    }

    internal bool RollbackAndReleaseSessionLocks(Guid sessionId)
    {
        bool hadLocks = ClipLocks.HeldBy(sessionId).Count > 0;
        bool hadSlaveWorkspace = _slaveWorkspaces.Remove(sessionId);
        if (_storage is null)
        {
            ClipLocks.ReleaseAllForSession(sessionId, rollback: false);
            if (hadLocks) _lockRevision++;
            return false;
        }
        var toRollback = ClipLocks.ReleaseAllForSession(sessionId, rollback: true);
        if (hadLocks) _lockRevision++;
        if (hadSlaveWorkspace)
            return toRollback.Count > 0 || hadLocks;
        if (toRollback.Count == 0) return false;
        ClipLocks.ApplyBaselines(_draft, toRollback);
        _preview = null;
        _dirty = ClipLocks.HasAnyDirtyLock || _scheduledSave is not null || _pendingChange is not null;
        Advance();
        return true;
    }

    private void MergeNewAssetsFromSlave(List<AssetItem> slaveAssets)
    {
        if (slaveAssets.Count == 0) return;
        var existingIds = _assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId))
            .Select(a => a.AssetId!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var asset in slaveAssets)
        {
            if (!string.IsNullOrWhiteSpace(asset.AssetId) && existingIds.Add(asset.AssetId!))
                _assets.Add(Decode<AssetItem>(Encode(asset)));
        }
    }

    private async Task<bool> ReplaySlaveHistoryToMainAsync(
        EditingSessionRegistry.SessionRecord slaveSession,
        SlaveProjectWorkspace workspace,
        IReadOnlySet<Guid> committingClipIds,
        EditingChange? overrideChange)
    {
        var path = workspace.History.GetPathFromRootToCurrent();
        bool committedAny = false;
        for (int i = 1; i < path.Count; i++)
        {
            var node = path[i];
            if (!ClipLockManager.HasClipSubsetDiff(_draft, node.Draft, committingClipIds))
                continue;

            _draft = ClipLockManager.MergeClipSubset(_draft, node.Draft, committingClipIds);
            MergeNewAssetsFromSlave(node.Assets);
            _preview = null;
            Advance();

            var stepChange = new EditingChange
            {
                ChangeReason = !string.IsNullOrWhiteSpace(node.ChangeReason) ? node.ChangeReason : (overrideChange?.ChangeReason ?? "Commit locked clip"),
                Detail = node.DetailedChangeReason,
                Operator = (int)node.Operator,
                OperatorName = !string.IsNullOrWhiteSpace(node.OperatorName) ? node.OperatorName : slaveSession.DisplayName,
                UserId = node.UserId != Guid.Empty ? node.UserId : slaveSession.UserId,
                UserName = !string.IsNullOrWhiteSpace(node.UserName) ? node.UserName : slaveSession.DisplayName,
            };

            await CommitUnlockedClipsAsync(
                committingClipIds,
                stepChange,
                rpcDomain: string.IsNullOrWhiteSpace(node.RpcDomain) ? HistoryDomains.LockCommit : node.RpcDomain,
                rpcOperation: string.IsNullOrWhiteSpace(node.RpcOperation) ? "ReleaseClipLocks" : node.RpcOperation).ConfigureAwait(false);
            committedAny = true;
        }

        if (ClipLockManager.HasClipSubsetDiff(_draft, workspace.Draft, committingClipIds))
        {
            _draft = ClipLockManager.MergeClipSubset(_draft, workspace.Draft, committingClipIds);
            MergeNewAssetsFromSlave(workspace.Assets);
            _preview = null;
            Advance();
            var finalChange = EnsureSlaveChangeAttribution(
                overrideChange ?? new() { ChangeReason = "Commit locked clips" },
                slaveSession);
            await CommitUnlockedClipsAsync(committingClipIds, finalChange).ConfigureAwait(false);
            committedAny = true;
        }

        return committedAny;
    }

    private static EditingChange EnsureSlaveChangeAttribution(EditingChange change, EditingSessionRegistry.SessionRecord slaveSession) => new()
    {
        ChangeReason = change.ChangeReason,
        Detail = change.Detail,
        Operator = change.Operator != 0 ? change.Operator : (int)ClipChangeOperatorKind.ExternalRPC,
        OperatorName = !string.IsNullOrWhiteSpace(change.OperatorName) ? change.OperatorName : slaveSession.DisplayName,
        UserId = change.UserId != Guid.Empty ? change.UserId : slaveSession.UserId,
        UserName = !string.IsNullOrWhiteSpace(change.UserName) ? change.UserName : slaveSession.DisplayName,
    };

    private async Task CommitUnlockedClipsAsync(IReadOnlySet<Guid> committingClipIds, EditingChange change,
        string rpcDomain = HistoryDomains.LockCommit, string rpcOperation = "ReleaseClipLocks")
    {
        var hadScheduledSave = _scheduledSave is not null;
        var hadScheduledAutoSave = _scheduledAutoSave is not null;
        var savedPendingChange = _pendingChange;
        CancelScheduledSave();
        _pendingChange = change;
        try
        {
            await SaveCoreAsync(noSlot: false, committingClipIds: committingClipIds, snapshotChangeOverride: change,
                rpcDomain: rpcDomain, rpcOperation: rpcOperation).ConfigureAwait(false);
        }
        finally
        {
            _pendingChange = savedPendingChange;
            if (hadScheduledSave) ScheduleSave(noSlot: false);
            else if (hadScheduledAutoSave) ScheduleSave(noSlot: true);
        }
    }

    private static EditingChange BuildLockCommitChange(IReadOnlyList<ClipLockManager.LockEntry> entries, EditingSessionRegistry.SessionRecord caller)
    {
        var lastChange = entries.LastOrDefault(e => e.PendingChange is not null)?.PendingChange;
        var reason = entries.Count == 1
            ? (lastChange?.ChangeReason is { Length: > 0 } r ? r : $"Commit locked clip {entries[0].ClipId}")
            : $"Commit {entries.Count} locked clips";
        var detail = entries.Count == 1
            ? (lastChange?.Detail is { Length: > 0 } d ? d : entries[0].Reason)
            : string.Join(", ", entries.Select(e => e.ClipId));
        return new()
        {
            ChangeReason = reason,
            Detail = detail,
            Operator = lastChange?.Operator ?? (int)ClipChangeOperatorKind.ExternalRPC,
            OperatorName = !string.IsNullOrWhiteSpace(lastChange?.OperatorName) ? lastChange.OperatorName : caller.DisplayName,
            UserId = lastChange is { UserId: var uid } && uid != Guid.Empty ? uid : caller.UserId,
            UserName = !string.IsNullOrWhiteSpace(lastChange?.UserName) ? lastChange.UserName : caller.DisplayName,
        };
    }

    private EditingRevision Version(bool changed = false) => new()
    {
        SessionId = _sessionId, Revision = _revision, SnapshotId = _draft.SnapshotID, IsDirty = _dirty, Changed = changed,
        ContentRevision = _contentRevision, Resumed = _resumedSession, LockRevision = _lockRevision
    };

    private EditingRevision Version(EditingSessionRegistry.SessionRecord? caller, bool changed = false)
    {
        if (caller is { Role: EditingSessionRole.Slave })
        {
            var ws = GetOrCreateSlaveWorkspace(caller);
            return new()
            {
                SessionId = _sessionId,
                Revision = ws.Revision,
                SnapshotId = ws.Draft.SnapshotID,
                IsDirty = ClipLocks.HasDirtyHeldBy(caller.SessionId) || ws.HasShadowEdits,
                Changed = changed,
                ContentRevision = ws.ContentRevision,
                Resumed = false,
                LockRevision = _lockRevision,
            };
        }
        return Version(changed);
    }

    internal EditingRevision GetRevision(EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        RefreshGlobalAssetRevision();
        return Version(caller);
    }

    internal EditingProjectState GetState(bool changed = false) => GetState(null, changed);

    internal EditingProjectState GetState(EditingSessionRegistry.SessionRecord? caller, bool changed = false)
    {
        RequireProject();
        if (caller is { Role: EditingSessionRole.Slave })
        {
            var ws = GetOrCreateSlaveWorkspace(caller);
            return new()
            {
                ProjectJson = Encode(ws.Project),
                TimelineJson = Encode(ws.Draft),
                AssetsJson = Encode(ws.Assets),
                Version = Version(caller, changed),
                ProjectRoot = _storage!.Root,
            };
        }
        return new() { ProjectJson = Encode(_project), TimelineJson = Encode(_draft), AssetsJson = Encode(_assets), Version = Version(changed), ProjectRoot = _storage!.Root };
    }

    internal RenderProjectStateResponse GetRenderState(RenderProjectStateRequest request, CancellationToken ct,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        RefreshGlobalAssetRevision();
        if ((!string.IsNullOrEmpty(request.ProjectRoot) && !string.Equals(_storage!.Root,
            ProjectOpenLock.Canonicalize(request.ProjectRoot), ProjectOpenLock.PathComparison))
            || request.SessionId != Guid.Empty && request.SessionId != _sessionId)
            throw new KeyNotFoundException("The editing session has changed.");

        if (caller is { Role: EditingSessionRole.Slave })
        {
            var ws = GetOrCreateSlaveWorkspace(caller);
            if (ws.Revision < request.MinimumRevision)
                throw new InvalidOperationException("The requested editing revision is unavailable.");
            bool slaveUnchanged = request.KnownRevision == ws.Revision;
            if (slaveUnchanged && !request.IncludeMedia)
                return new() { SessionId = _sessionId, Revision = ws.Revision };

            var (sProject, sDraft, sAssets) = ws.Preview ?? (ws.Project, ws.Draft, ws.Assets);
            var sDuration = (ws.Preview is null ? ws.RenderDuration : ws.PreviewDuration) ?? sDraft.Duration;
            var slaveState = ws.RenderState ??= BuildRenderState(sProject, sDraft, sAssets, ws.Revision, sDuration, ws.GlobalAssets);
            if (!request.IncludeMedia) return slaveState;
            var sMedia = BuildRenderMedia(sDraft, slaveState.Assets, ct);
            return new()
            {
                SessionId = _sessionId, Revision = ws.Revision,
                ProjectJson = slaveUnchanged ? "" : slaveState.ProjectJson, TimelineJson = slaveUnchanged ? "" : slaveState.TimelineJson,
                Media = sMedia,
                CachedMedia = request.PreferLocalMedia ? BuildLocalCachedMedia(sMedia) : null,
            };
        }

        if (_revision < request.MinimumRevision)
            throw new InvalidOperationException("The requested editing revision is unavailable.");
        bool unchanged = request.KnownRevision == _revision;
        if (unchanged && !request.IncludeMedia)
            return new() { SessionId = _sessionId, Revision = _revision };

        var (project, draft, assets) = _preview ?? (_project, _draft, _assets);
        var duration = (_preview is null ? _renderDuration : _previewDuration) ?? draft.Duration;
        var state = _renderState ??= BuildRenderState(project, draft, assets, _revision, duration, _globalAssets);
        if (!request.IncludeMedia) return state;
        var media = BuildRenderMedia(draft, state.Assets, ct);
        return new()
        {
            SessionId = _sessionId, Revision = _revision,
            ProjectJson = unchanged ? "" : state.ProjectJson, TimelineJson = unchanged ? "" : state.TimelineJson,
            Media = media,
            CachedMedia = request.PreferLocalMedia ? BuildLocalCachedMedia(media) : null,
        };
    }

    private CachedRenderMedia BuildLocalCachedMedia(List<RenderMediaFile> media)
    {
        var cached = new CachedRenderMedia { SnapshotRoot = Path.Combine(_storage!.Root, "references") };
        foreach (var file in media.Where(file => file.Source.Length > 0))
            if (_renderMedia.TryGetValue(file.Id, out var source)) cached.Paths[file.Source] = source.Path;
        var snapshots = media.Where(file => file.ProjectRelativePath.Length > 0)
            .DistinctBy(file => file.ProjectRelativePath)
            .OrderBy(file => file.ProjectRelativePath, StringComparer.Ordinal).ToArray();
        if (snapshots.Length == 0) return cached;
        cached.SnapshotVersion = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\n', snapshots.Select(file => $"{file.ProjectRelativePath}\t{file.ETag}")))));
        return cached;
    }

    private RenderProjectStateResponse BuildRenderState(ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets,
        long revision, uint duration, List<AssetPathEntry> extraGlobalAssets)
    {
        var clips = draft.Clips.Where(c => c.ClipType != ClipMode.MarkingClip
            || string.Equals(c.TypeName, "RenderOutputClip", StringComparison.Ordinal)).ToArray();
        var projectPaths = assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId))
            .ToDictionary(a => a.AssetId!,
                a => !string.IsNullOrWhiteSpace(a.Path) ? a.Path!
                    : !string.IsNullOrWhiteSpace(a.FilePayloadId) ? FilePayloadReference.CreatePath(a.FilePayloadId!) : string.Empty,
                StringComparer.Ordinal);
        var globalAssets = extraGlobalAssets;
        if (_assetLibrary is not null)
            globalAssets = _assetLibrary.ReadGlobalAssets()
                .Where(a => !string.IsNullOrWhiteSpace(a.AssetId) && !string.IsNullOrWhiteSpace(a.Path))
                .Select(a => new AssetPathEntry { AssetId = a.AssetId!, Path = a.Path! })
                .Concat(globalAssets)
                .DistinctBy(a => a.AssetId, StringComparer.Ordinal)
                .ToList();
        return new()
        {
            SessionId = _sessionId, Revision = revision, ProjectJson = Encode(project),
            TimelineJson = Encode(new DraftStructureJSON
            {
                Clips = clips, SoundTracks = draft.SoundTracks, Duration = duration, AudioDuration = draft.AudioDuration,
                MutedTracks = draft.MutedTracks, ProjectSettings = draft.ProjectSettings
            }),
            Assets = projectPaths.Select(a => new AssetPathEntry { AssetId = a.Key, Path = a.Value })
                .Concat(globalAssets.Where(a => !projectPaths.ContainsKey(a.AssetId)))
                .Where(a => !string.IsNullOrWhiteSpace(a.Path)).ToList()
        };
    }

    private void Advance(bool contentChanged = true)
    {
        _revision++;
        if (contentChanged)
        {
            _contentRevision++;
            _lastContentRevision = _revision;
            _resumedSession = false;
        }
        _renderState = null;
    }

    private (ProjectJSONStructure Project, DraftStructureJSON Draft, List<AssetItem> Assets) DecodeDraft(ApplyDraftStateRequest request, bool validateLengths,
        ProjectJSONStructure? baseProject = null, DraftStructureJSON? baseDraft = null)
    {
        var refProject = baseProject ?? _project;
        var refDraft = baseDraft ?? _draft;
        var draft = Decode<DraftStructureJSON>(request.TimelineJson);
        if (draft.Clips is null || draft.SoundTracks is null) throw new InvalidDataException("Invalid timeline collections.");
        if (draft.Clips.Any(c => c is null) || draft.Clips.Select(c => c.Id).Distinct().Count() != draft.Clips.Length
            || draft.SoundTracks.Any(t => t is null))
            throw new InvalidDataException("Invalid or duplicate timeline clip.");
        if (validateLengths)
        {
            var lengths = request.ClipLengths.ToDictionary(c => c.Id);
            foreach (var clip in draft.Clips)
            {
                if (!lengths.ContainsKey(clip.Id) && !clip.IsInfiniteLength && clip.SourceDuration is > 0 && clip.Duration > clip.SourceDuration.Value)
                    throw new ArgumentException($"Clip {clip.Id} has an invalid length of {clip.Duration} frames, larger than its source ({clip.SourceDuration}).");
            }
            foreach (var clip in lengths.Values)
                if (clip.Maximum > 0 && clip.Length > clip.Maximum)
                    throw new ArgumentException($"Clip {clip.Id} has an invalid length of {clip.Length} frames, larger than its source ({clip.Maximum}).");
        }
        var project = string.IsNullOrEmpty(request.ProjectJson) ? refProject : Decode<ProjectJSONStructure>(request.ProjectJson);
        var assets = Decode<List<AssetItem>>(request.AssetsJson);
        _ = assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!);
        project.SnapshotIDMapping = refProject.SnapshotIDMapping;
        project.LastSnapshotID = refDraft.SnapshotID;
        project.NormallyExited = refProject.NormallyExited;
        if (refProject.ProjectUniqueId != Guid.Empty && project.ProjectUniqueId == Guid.Empty)
            project.ProjectUniqueId = refProject.ProjectUniqueId;
        if (refProject.ProjectUniqueId != Guid.Empty && project.ProjectUniqueId != refProject.ProjectUniqueId)
            throw new ArgumentException("The project ID cannot change.");
        if (baseDraft is null) _current?.CopyTo(draft);
        draft.SnapshotID = refDraft.SnapshotID;
        return (project, draft, assets);
    }

    private static void ValidateScopedClipLengths(DraftStructureJSON incoming, ApplyDraftStateRequest request, IReadOnlySet<Guid> scope)
    {
        var lengths = request.ClipLengths.ToDictionary(c => c.Id);
        foreach (var clip in incoming.Clips)
        {
            if (!scope.Contains(clip.Id)) continue;
            if (!lengths.ContainsKey(clip.Id) && !clip.IsInfiniteLength && clip.SourceDuration is > 0 && clip.Duration > clip.SourceDuration.Value)
                throw new ArgumentException($"Clip {clip.Id} has an invalid length of {clip.Duration} frames, larger than its source ({clip.SourceDuration}).");
        }
        foreach (var clip in lengths.Values)
            if (scope.Contains(clip.Id) && clip.Maximum > 0 && clip.Length > clip.Maximum)
                throw new ArgumentException($"Clip {clip.Id} has an invalid length of {clip.Length} frames, larger than its source ({clip.Maximum}).");
    }

    private static DraftStructureJSON MergeScopedClips(DraftStructureJSON current, DraftStructureJSON incoming, IReadOnlySet<Guid> scope)
    {
        var merged = Decode<DraftStructureJSON>(Encode(current));
        if (scope.Count == 0) return merged;

        var incomingById = incoming.Clips.ToDictionary(c => c.Id);
        var scopedAudioIds = new HashSet<Guid>(scope);
        foreach (var clip in current.Clips.Concat(incoming.Clips))
        {
            if (scope.Contains(clip.Id) && Guid.TryParse(clip.BindedSoundTrack, out var boundId) && boundId != Guid.Empty)
                scopedAudioIds.Add(boundId);
        }

        bool IsScopedAudio(SoundtrackDTO track)
        {
            if (Guid.TryParse(track.Id, out var tid) && scopedAudioIds.Contains(tid)) return true;
            if (bool.TryParse(track.MetaData?.GetValueOrDefault("GeneratedFromVideo")?.ToString(), out var isGen) && isGen
                && Guid.TryParse(track.MetaData?.GetValueOrDefault("SourceClipId")?.ToString(), out var srcId)
                && scope.Contains(srcId))
                return true;
            return false;
        }

        var nextClips = merged.Clips.Where(c => !scope.Contains(c.Id)).ToList();
        foreach (var id in scope)
        {
            if (incomingById.TryGetValue(id, out var updated))
                nextClips.Add(updated);
        }

        var nextAudio = merged.SoundTracks.Where(t => !IsScopedAudio(t)).ToList();
        foreach (var track in incoming.SoundTracks)
        {
            if (IsScopedAudio(track))
                nextAudio.Add(track);
        }

        merged.Clips = nextClips.ToArray();
        merged.SoundTracks = nextAudio.ToArray();
        merged.Duration = merged.Clips
            .Where(c => c.ClipType != ClipMode.AudioClip
                && !(c.ClipType == ClipMode.MarkingClip && string.Equals(c.TypeName, "RenderOutputClip", StringComparison.Ordinal)))
            .Select(c => (uint)Math.Min((ulong)c.StartFrame + c.Duration, uint.MaxValue))
            .DefaultIfEmpty()
            .Max();
        merged.AudioDuration = merged.Clips
            .Where(c => c.ClipType == ClipMode.AudioClip)
            .Select(c => (uint)Math.Min((ulong)c.StartFrame + c.Duration, uint.MaxValue))
            .Concat(merged.SoundTracks.Select(t => (uint)Math.Min((ulong)t.StartFrame + t.Duration, uint.MaxValue)))
            .DefaultIfEmpty()
            .Max();
        return merged;
    }

    private void SetDraft(ApplyDraftStateRequest request, bool validateLengths)
    {
        (_project, _draft, _assets) = DecodeDraft(request, validateLengths);
        _globalAssets = request.GlobalAssets;
        _renderDuration = request.RenderDuration;
        _preview = null;
        Advance();
    }

    private static bool IsHistoryNeutralChange(
        ProjectJSONStructure beforeProject, DraftStructureJSON beforeDraft, List<AssetItem> beforeAssets,
        ProjectJSONStructure afterProject, DraftStructureJSON afterDraft, List<AssetItem> afterAssets)
    {
        var beforeState = new HistoryMaterializedState
        {
            Project = HistoryProjectMetadata.Capture(beforeProject, beforeDraft),
            Timeline = beforeDraft,
            Assets = beforeAssets,
            Resources = []
        };
        var afterState = new HistoryMaterializedState
        {
            Project = HistoryProjectMetadata.Capture(afterProject, afterDraft),
            Timeline = afterDraft,
            Assets = afterAssets,
            Resources = []
        };
        return !ProjectHistoryPatchCodec.HasStateChanges(beforeState, afterState);
    }

    private static bool ProjectPropertiesChanged(ProjectJSONStructure before, ProjectJSONStructure after)
        => !DictionaryEquals(before.Properties, after.Properties)
            || !DictionaryEquals(before.UserDefinedProperties, after.UserDefinedProperties);

    private static bool DictionaryEquals(Dictionary<string, string>? left, Dictionary<string, string>? right)
    {
        var l = left ?? [];
        var r = right ?? [];
        if (l.Count != r.Count) return false;
        foreach (var (k, v) in l)
            if (!r.TryGetValue(k, out var rv) || !string.Equals(v, rv, StringComparison.Ordinal))
                return false;
        return true;
    }

    private async Task WriteProjectMetadataDirectlyAsync(bool updateContentRevision)
    {
        var storage = _storage!;
        _project.LastSnapshotID = _draft.SnapshotID;
        _project.LastChanged = DateTime.Now;
        if (_project.ProjectUniqueId == Guid.Empty) _project.ProjectUniqueId = Guid.NewGuid();
        await storage.WriteProjectAsync(_project).ConfigureAwait(false);
        Advance(contentChanged: updateContentRevision);
    }

    internal async Task<EditingRevision> ApplyAsync(ApplyDraftStateRequest request, EditingSessionRegistry.SessionRecord? caller = null,
        string rpcDomain = HistoryDomains.Timeline, string rpcOperation = "ApplyDraftState")
    {
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        if (effectiveCaller.Role == EditingSessionRole.Slave)
            return ApplySlave(request, effectiveCaller, rpcDomain, rpcOperation);
        if (_batch is not null)
        {
            if (request.BatchId != _batch.Id) throw new InvalidOperationException("An editing batch is being committed.");
            return Version();
        }
        if (request.PreviewOnly)
        {
            _preview = DecodeDraft(request, validateLengths: false);
            _previewDuration = request.RenderDuration;
            _globalAssets = request.GlobalAssets;
            Advance(contentChanged: false);
            return Version(true);
        }
        if (!request.NoSave) RequireWritable();
        ProjectJSONStructure project;
        DraftStructureJSON draft;
        List<AssetItem> assets;
        if (!request.NoSave && request.ScopedClipIds.Count > 0)
        {
            var incoming = DecodeDraft(request, validateLengths: false);
            var scope = request.ScopedClipIds.Where(id => id != Guid.Empty).ToHashSet();
            ValidateScopedClipLengths(incoming.Draft, request, scope);
            project = _project;
            assets = _assets;
            draft = MergeScopedClips(_draft, incoming.Draft, scope);
        }
        else
        {
            (project, draft, assets) = DecodeDraft(request, validateLengths: !request.NoSave);
        }
        ClipLockManager.EditValidation? lockValidation = null;
        if (!request.NoSave)
        {
            var diff = ClipLocks.ComputeDiff(_project, _draft, _assets, project, draft, assets);
            lockValidation = ClipLocks.ValidateAndClassify(effectiveCaller, diff, draft);
            if (IsHistoryNeutralChange(_project, _draft, _assets, project, draft, assets)
                && ProjectPropertiesChanged(_project, project))
            {
                _project.Properties = new(project.Properties);
                _project.UserDefinedProperties = new(project.UserDefinedProperties);
                _globalAssets = request.GlobalAssets;
                _preview = null;
                _lastApplySuppressedSnapshot = false;
                await WriteProjectMetadataDirectlyAsync(updateContentRevision: true).ConfigureAwait(false);
                return Version(true);
            }
        }
        (_project, _draft, _assets) = (project, draft, assets);
        _globalAssets = request.GlobalAssets;
        _renderDuration = request.RenderDuration;
        _preview = null;
        _lastApplySuppressedSnapshot = lockValidation?.SuppressSnapshot == true;
        Advance();
        if (!request.NoSave)
        {
            if (lockValidation is not null && ClipLocks.ApplyPostEditTracking(effectiveCaller, lockValidation, _draft, request.Change))
                _lockRevision++;
            _dirty = true;
            if (lockValidation?.SuppressSnapshot != true)
            {
                if (!request.AutoSave)
                {
                    _pendingChange = request.Change;
                    _pendingRpcDomain = HistoryDomains.Timeline;
                    _pendingRpcOperation = "ApplyDraftState";
                }
                ScheduleSave(request.AutoSave);
            }
        }
        return Version(true);
    }

    private EditingRevision ApplySlave(ApplyDraftStateRequest request, EditingSessionRegistry.SessionRecord caller,
        string rpcDomain, string rpcOperation)
    {
        var ws = GetOrCreateSlaveWorkspace(caller);
        if (request.PreviewOnly)
        {
            ws.Preview = DecodeDraft(request, validateLengths: false, baseProject: ws.Project, baseDraft: ws.Draft);
            ws.PreviewDuration = request.RenderDuration;
            ws.GlobalAssets = request.GlobalAssets;
            ws.Advance(contentChanged: false);
            return Version(caller, true);
        }
        if (!request.NoSave) RequireWritable();
        ProjectJSONStructure project;
        DraftStructureJSON draft;
        List<AssetItem> assets;
        if (!request.NoSave && request.ScopedClipIds.Count > 0)
        {
            var incoming = DecodeDraft(request, validateLengths: false, baseProject: ws.Project, baseDraft: ws.Draft);
            var scope = request.ScopedClipIds.Where(id => id != Guid.Empty).ToHashSet();
            ValidateScopedClipLengths(incoming.Draft, request, scope);
            project = ws.Project;
            assets = ws.Assets;
            draft = MergeScopedClips(ws.Draft, incoming.Draft, scope);
        }
        else
        {
            (project, draft, assets) = DecodeDraft(request, validateLengths: !request.NoSave, baseProject: ws.Project, baseDraft: ws.Draft);
        }

        ClipLockManager.EditValidation? lockValidation = null;
        ClipLockManager.DraftDiff? diff = null;
        if (!request.NoSave)
        {
            diff = ClipLocks.ComputeDiff(ws.Project, ws.Draft, ws.Assets, project, draft, assets);
            lockValidation = ClipLocks.ValidateAndClassify(caller, diff, draft, allowShadowEdit: ws.ShadowEditEnabled);
        }

        ws.CommitLocalChange(
            project, draft, assets,
            request.GlobalAssets.Count > 0 ? request.GlobalAssets : ws.GlobalAssets,
            request.RenderDuration,
            request.Change,
            rpcDomain,
            rpcOperation,
            touchedShadowClips: lockValidation is { ShadowTouchedIds.Count: > 0 });

        if (!request.NoSave)
        {
            if (lockValidation is not null && ClipLocks.ApplyPostEditTracking(caller, lockValidation, ws.Draft, request.Change))
                _lockRevision++;
            // Propagate pure asset additions to Main so uploaded/imported project assets are immediately visible globally.
            if (diff is { ResourceChanged: true, HasClipChanges: false })
            {
                MergeNewAssetsFromSlave(ws.Assets);
                Advance();
            }
        }
        return Version(caller, true);
    }

    internal async Task FlushPendingSaveIfNeededAsync()
    {
        if (_storage is null || _readOnly || _needsHistoryMigration || _batch is not null) return;
        if (_scheduledSave is null && _pendingChange is null) return;
        CancelScheduledSave();
        await SaveCoreAsync(noSlot: false, rpcDomain: _pendingRpcDomain, rpcOperation: _pendingRpcOperation,
            rpcParametersSummary: _pendingRpcParams).ConfigureAwait(false);
        _pendingChange = null;
        _pendingRpcParams = "";
    }

    private async Task CommitResourceHistoryAsync(ResourceHistoryCommitNotification commit)
    {
        if (_storage is null || _readOnly || _needsHistoryMigration || _history?.HasDatabase != true) return;
        _lastResources = commit.Resources.Select(r => r.Clone()).ToList();
        _lastResourceRevision = commit.Revision;

        var history = _history!;
        var draft = ClipLocks.ProjectSnapshotDraft(_draft, null);
        var parentId = _lastCommittedNodeId != Guid.Empty && history.Exists(_lastCommittedNodeId)
            ? _lastCommittedNodeId
            : (draft.SnapshotID != Guid.Empty && history.Exists(draft.SnapshotID) ? draft.SnapshotID : Guid.Empty);
        var currentState = BuildCurrentMaterializedState(draft);
        var owner = Sessions.DefaultOwner;
        var changedByUser = _draft.ChangedByUser != Guid.Empty ? _draft.ChangedByUser : owner.UserId;
        var changedByUserDisplayName = !string.IsNullOrWhiteSpace(_draft.ChangedByUserDisplayName)
            ? _draft.ChangedByUserDisplayName
            : owner.DisplayName ?? string.Empty;
        var operatorDetailName = !string.IsNullOrWhiteSpace(_draft.OperatorDetailName)
            ? _draft.OperatorDetailName
            : changedByUserDisplayName;

        var meta = new HistoryCommitMetadata(
            ChangeReason: commit.ChangeReason,
            DetailedChangeReason: commit.Detail,
            Operator: ClipChangeOperatorKind.User,
            OperatorDetailName: operatorDetailName,
            ChangedByUser: changedByUser,
            ChangedByUserDisplayName: changedByUserDisplayName,
            RpcDomain: HistoryDomains.Resource,
            RpcOperation: commit.RpcOperation,
            RpcParametersSummary: commit.ParametersSummary);

        var node = await history.CommitMappingSnapshotAsync(
            parentId: parentId,
            projectNodeId: parentId,
            resourceHistoryNodeId: commit.ResourceHistoryNodeId,
            currentState: currentState,
            metadata: meta,
            isDirty: true).ConfigureAwait(false);

        _lastCommittedNodeId = node.Id;
        _lastCommittedState = currentState.DeepClone();
        _draft.SnapshotID = node.Id;
        _draft.PreviousSnapshot = node.ParentId;
        _draft.SavedAt = node.SavedAtLocal;
        _draft.ChangeReason = meta.ChangeReason;
        _draft.DetailedChangeReason = meta.DetailedChangeReason;
        _draft.Operator = meta.Operator;
        _project.LastSnapshotID = node.Id;
        _project.NormallyExited = false;
        _project.LastChanged = DateTime.Now;
        if (_project.ProjectUniqueId == Guid.Empty) _project.ProjectUniqueId = Guid.NewGuid();
        _current = ProjectSnapshotStore.CreateRecord(_draft, $"node_{node.Id}", true);
        await _storage.WriteProjectAsync(_project).ConfigureAwait(false);
        _dirty = true;
        Advance();
    }

    private HistoryMaterializedState BuildCurrentMaterializedState(DraftStructureJSON? draftOverride = null)
    {
        var d = draftOverride ?? _draft;
        return new HistoryMaterializedState
        {
            Project = HistoryProjectMetadata.Capture(_project, d),
            Timeline = Decode<DraftStructureJSON>(Encode(d)),
            Assets = Decode<List<AssetItem>>(Encode(_assets)),
            Resources = _lastResources.Select(r => r.Clone()).ToList(),
            ResourceRevision = _lastResourceRevision
        };
    }

    internal void CancelPendingSave()
    {
        RequireProject();
        CancelScheduledSave();
        _pendingChange = null;
    }

    private void CancelScheduledSave()
    {
        Cancel(ref _scheduledSave);
        Cancel(ref _scheduledAutoSave);
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    private void ScheduleSave(bool noSlot)
    {
        if (noSlot) Cancel(ref _scheduledAutoSave);
        else Cancel(ref _scheduledSave);
        var source = new CancellationTokenSource();
        if (noSlot) _scheduledAutoSave = source;
        else _scheduledSave = source;
        var token = source.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(noSlot ? 3000 : 600, token).ConfigureAwait(false);
                await Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(noSlot ? _scheduledAutoSave : _scheduledSave, source)) return;
                    if (noSlot && _scheduledSave is not null)
                    {
                        ScheduleSave(noSlot: true);
                        return;
                    }
                    await SaveCoreAsync(noSlot, rpcDomain: _pendingRpcDomain, rpcOperation: _pendingRpcOperation,
                        rpcParametersSummary: _pendingRpcParams).ConfigureAwait(false);
                    if (noSlot) Cancel(ref _scheduledAutoSave);
                    else Cancel(ref _scheduledSave);
                    _pendingChange = null;
                }
                finally { Gate.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Logger.Log(ex, "Save editing project snapshot");
                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (noSlot && ReferenceEquals(_scheduledAutoSave, source)) Cancel(ref _scheduledAutoSave);
                    if (!noSlot && ReferenceEquals(_scheduledSave, source)) Cancel(ref _scheduledSave);
                }
                finally { Gate.Release(); }
            }
        });
    }

    internal async Task<EditingRevision> SaveAsync(SaveEditingProjectRequest request, EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireWritable();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        if (effectiveCaller.Role == EditingSessionRole.Slave)
        {
            if (request.State is { } slaveState)
                return ApplySlave(slaveState, effectiveCaller, HistoryDomains.Timeline, "SaveProject");
            return Version(effectiveCaller);
        }
        if (_batch is not null) throw new InvalidOperationException("An editing batch is being committed.");
        if (request.PendingOnly && _scheduledSave is null && _pendingChange is null && _draft.SnapshotID != Guid.Empty)
        {
            Cancel(ref _scheduledAutoSave);
            return Version();
        }
        if (request.State is { } state)
        {
            ProjectJSONStructure project;
            DraftStructureJSON draft;
            List<AssetItem> assets;
            if (state.ScopedClipIds.Count > 0)
            {
                var incoming = DecodeDraft(state, validateLengths: false);
                var scope = state.ScopedClipIds.Where(id => id != Guid.Empty).ToHashSet();
                ValidateScopedClipLengths(incoming.Draft, state, scope);
                project = _project;
                assets = _assets;
                draft = MergeScopedClips(_draft, incoming.Draft, scope);
            }
            else
            {
                (project, draft, assets) = DecodeDraft(state, validateLengths: true);
            }
            var diff = ClipLocks.ComputeDiff(_project, _draft, _assets, project, draft, assets);
            var validation = ClipLocks.ValidateAndClassify(effectiveCaller, diff, draft);
            if (!request.NoSlot && _scheduledSave is null && _pendingChange is null
                && IsHistoryNeutralChange(_project, _draft, _assets, project, draft, assets)
                && ProjectPropertiesChanged(_project, project))
            {
                _project.Properties = new(project.Properties);
                _project.UserDefinedProperties = new(project.UserDefinedProperties);
                _globalAssets = state.GlobalAssets;
                _preview = null;
                await WriteProjectMetadataDirectlyAsync(updateContentRevision: true).ConfigureAwait(false);
                return Version(true);
            }
            (_project, _draft, _assets) = (project, draft, assets);
            _globalAssets = state.GlobalAssets;
            _renderDuration = state.RenderDuration;
            _preview = null;
            Advance();
            if (ClipLocks.ApplyPostEditTracking(effectiveCaller, validation, _draft, state.Change))
                _lockRevision++;
            if (!validation.SuppressSnapshot)
                _pendingChange ??= state.Change;
            else if (request.NoSlot)
            {
                _dirty = true;
                return Version(true);
            }
            else if (_pendingChange is null)
            {
                _dirty = true;
                return Version(true);
            }
        }
        CancelScheduledSave();
        await SaveCoreAsync(request.NoSlot).ConfigureAwait(false);
        _pendingChange = null;
        return Version(true);
    }

    private async Task SaveCoreAsync(bool noSlot, Guid requestedId = default, IReadOnlySet<Guid>? committingClipIds = null,
        EditingChange? snapshotChangeOverride = null, string rpcDomain = HistoryDomains.Timeline,
        string rpcOperation = "SaveProject", string rpcParametersSummary = "",
        bool forceFullSnapshot = false, string snapshotReasonOverride = "",
        IReadOnlyCollection<Guid>? additionalResourceVersionRefs = null)
    {
        var storage = _storage!;
        var history = _history!;
        var project = _project;
        var draft = ClipLocks.ProjectSnapshotDraft(_draft, committingClipIds);
        project.PluginUsed = draft.Clips.Select(c => c.FromPlugin)
            .Concat(draft.Clips.SelectMany(c => c.Effects?.Select(e => e.FromPlugin) ?? []))
            .Concat(draft.Clips.SelectMany(c => c.EffectProviders?.Select(e => e.FromPlugin) ?? []))
            .Where(id => !string.IsNullOrEmpty(id) && !id.StartsWith("projectFrameCut.Render.", StringComparison.Ordinal))
            .Distinct().ToList();

        var parentId = _lastCommittedNodeId != Guid.Empty && history.Exists(_lastCommittedNodeId)
            ? _lastCommittedNodeId
            : (draft.SnapshotID != Guid.Empty && history.Exists(draft.SnapshotID) ? draft.SnapshotID : Guid.Empty);
        var create = !noSlot || _pendingChange is not null || parentId == Guid.Empty;
        var afterState = BuildCurrentMaterializedState(draft);

        if (create && !_needsHistoryMigration)
        {
            var changeToRecord = snapshotChangeOverride ?? _pendingChange;
            var meta = new HistoryCommitMetadata(
                ChangeReason: changeToRecord?.ChangeReason ?? draft.ChangeReason ?? "",
                DetailedChangeReason: changeToRecord?.Detail ?? draft.DetailedChangeReason ?? "",
                Operator: changeToRecord is not null ? (ClipChangeOperatorKind)changeToRecord.Operator : draft.Operator,
                OperatorDetailName: changeToRecord?.OperatorName ?? draft.OperatorDetailName ?? "",
                ChangedByUser: changeToRecord?.UserId ?? draft.ChangedByUser,
                ChangedByUserDisplayName: changeToRecord?.UserName ?? draft.ChangedByUserDisplayName ?? "",
                RpcDomain: rpcDomain,
                RpcOperation: rpcOperation,
                RpcParametersSummary: rpcParametersSummary,
                ForceFullSnapshot: forceFullSnapshot,
                SnapshotReasonOverride: snapshotReasonOverride);

            var committed = await history.CommitChangeAsync(
                parentId, afterState, meta, isDirty: true, requestedId: requestedId,
                beforeStateOverride: _lastCommittedState,
                additionalResourceVersionRefs: additionalResourceVersionRefs,
                skipIfNoDiff: !forceFullSnapshot).ConfigureAwait(false);

            if (committed is not null)
            {
                _lastCommittedNodeId = committed.Id;
                _lastCommittedState = afterState.DeepClone();
                draft.SnapshotID = committed.Id;
                draft.PreviousSnapshot = committed.ParentId;
                draft.SavedAt = committed.SavedAtLocal;
                _draft.SnapshotID = committed.Id;
                _draft.PreviousSnapshot = committed.ParentId;
                _draft.SavedAt = committed.SavedAtLocal;
                if (changeToRecord is { } recorded)
                {
                    _draft.ChangeReason = recorded.ChangeReason;
                    _draft.DetailedChangeReason = recorded.Detail;
                    _draft.Operator = (ClipChangeOperatorKind)recorded.Operator;
                    _draft.OperatorDetailName = recorded.OperatorName;
                    _draft.ChangedByUser = recorded.UserId;
                    _draft.ChangedByUserDisplayName = recorded.UserName;
                }
                _current = ProjectSnapshotStore.CreateRecord(draft, $"node_{committed.Id}", true);
            }
        }

        project.LastSnapshotID = _draft.SnapshotID;
        project.NormallyExited = noSlot && !ClipLocks.HasAnyDirtyLock;
        project.LastChanged = DateTime.Now;
        if (project.ProjectUniqueId == Guid.Empty) project.ProjectUniqueId = Guid.NewGuid();
        if (noSlot) await storage.WriteTimelineAsync(storage.Root, draft, _assets).ConfigureAwait(false);
        await storage.WriteProjectAsync(project).ConfigureAwait(false);
        if (noSlot && history.HasDatabase)
        {
            var ptr = history.RecordPointer(_draft.SnapshotID, ClipLocks.HasAnyDirtyLock);
            _current = ProjectSnapshotStore.CreateRecord(draft, $"node_{ptr.NodeId}", ptr.IsDirty);
        }
        _dirty = !noSlot || ClipLocks.HasAnyDirtyLock;
        Advance(contentChanged: false);
    }

    internal HistoryGraphResponse GetHistory(EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        if (caller is { Role: EditingSessionRole.Slave })
            return GetOrCreateSlaveWorkspace(caller).History.GetGraph();
        if (_history!.HasDatabase) return _history.GetGraph(_draft.SnapshotID);
        return ProjectHistoryStore.ReadLegacyGraph(_storage!.Root, _project);
    }

    internal async Task<EditingRevision> NavigateAsync(EditingOperation operation, Guid snapshotId,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        if (effectiveCaller.Role == EditingSessionRole.Slave)
        {
            var ws = GetOrCreateSlaveWorkspace(effectiveCaller);
            if (!ws.Navigate(operation, snapshotId))
                return Version(effectiveCaller);
            if (ClipLocks.RecomputeSessionLockDirtyState(effectiveCaller.SessionId, ws.Draft, _draft))
                _lockRevision++;
            return Version(effectiveCaller, true);
        }
        RequireMaster(effectiveCaller, "navigate project history");
        if (ClipLocks.HasAnyLock) throw ClipLocks.CreateAnyLockConflictException("navigate project history");
        if (_batch is not null) throw new InvalidOperationException("An editing batch is being committed.");
        var history = _history!;
        if (!history.HasDatabase) throw new InvalidOperationException("Project history migration must finish before navigating history.");
        var current = _draft.SnapshotID;
        Guid? resolvedTarget = operation switch
        {
            EditingOperation.Undo => history.Previous(current),
            EditingOperation.Redo => history.Next(current) is var next && next != Guid.Empty ? next : null,
            EditingOperation.RestoreSnapshot => snapshotId,
            _ => null
        };
        if (resolvedTarget is not { } targetId) return Version();
        bool hasUncommittedOriginContent = targetId == ProjectHistoryService.OriginSnapshotId
            && ((_draft.Clips?.Length ?? 0) > 0 || (_draft.SoundTracks?.Length ?? 0) > 0 || _assets.Count > 0 || _lastResources.Count > 0);
        if (targetId == current && !hasUncommittedOriginContent) return Version();
        if (!history.Exists(targetId)) throw new KeyNotFoundException("Project history snapshot not found.");

        var state = history.MaterializeState(targetId, current, BuildCurrentMaterializedState(), projectOverride: _project);
        if (_resources is not null && !_readOnly)
        {
            var mappedResourceNodeId = history.ResolveResourceHistoryNodeId(targetId);
            if (_resources.HasHistoryEnabled("project") && mappedResourceNodeId is { } resNodeId)
            {
                await _resources.RestoreProjectHistoryNodeAsync(resNodeId).ConfigureAwait(false);
                var captured = await _resources.CaptureProjectSnapshotAsync().ConfigureAwait(false);
                state.Resources = captured.Resources;
                state.ResourceRevision = captured.Revision;
            }
            else if (_resources.HasHistoryEnabled("project") && mappedResourceNodeId is null)
            {
                await _resources.RestoreProjectHistoryNodeAsync(ResourceHistoryService.OriginNodeId).ConfigureAwait(false);
                var captured = await _resources.CaptureProjectSnapshotAsync().ConfigureAwait(false);
                state.Resources = captured.Resources;
                state.ResourceRevision = captured.Revision;
            }
            else if (history.Database is not null)
            {
                ProjectHistoryResourceFiles.SwitchResourceStateTo(
                    ProjectResourceService.GetProjectResourcesRoot(_storage!.Root), history.HistoryRoot, history.Database, state.Resources);
                await _resources.ApplyRestoredProjectStateAsync(state.Resources, state.ResourceRevision).ConfigureAwait(false);
            }
        }

        if (!_readOnly)
        {
            var ptr = history.RecordPointer(targetId, true);
            _current = ProjectSnapshotStore.CreateRecord(state.Timeline, $"node_{ptr.NodeId}", true);
        }
        else
        {
            _current = ProjectSnapshotStore.CreateRecord(state.Timeline, $"node_{targetId}", false);
        }
        CancelScheduledSave();
        _pendingChange = null;
        state.Project.ApplyTo(_project);
        _project.LastSnapshotID = targetId;
        _project.NormallyExited = false;
        _draft = state.Timeline;
        _assets = state.Assets;
        _lastResources = state.Resources.Select(r => r.Clone()).ToList();
        _lastResourceRevision = state.ResourceRevision;
        _lastCommittedNodeId = targetId;
        _lastCommittedState = state.DeepClone();
        _preview = null;
        _renderDuration = null;
        _dirty = !_readOnly;
        Advance();
        return Version(true);
    }

    internal async Task<EditingProjectState> BeginBatchAsync(Guid id)
    {
        RequireWritable();
        if (id == Guid.Empty || _batch is not null || _history!.Exists(id))
            throw new ArgumentException("Use a new batch ID.");
        await SaveAsync(new() { PendingOnly = true }).ConfigureAwait(false);
        return GetState();
    }

    internal Task PrepareBatchAsync(EditingSnapshotRequest request)
    {
        RequireWritable();
        // Hybrid history snapshots already embed full ProjectSettingsSnapshot on every snapshot node.
        return Task.CompletedTask;
    }

    internal async Task<EditingRevision> CommitBatchAsync(ApplyDraftStateRequest request)
    {
        RequireWritable();
        if (_batch?.Id == request.BatchId) return Version();
        if (request.BatchId == Guid.Empty || _batch is not null || _history!.Exists(request.BatchId))
            throw new ArgumentException("Invalid editing batch.");
        var (nextProject, nextDraft, nextAssets) = DecodeDraft(request, validateLengths: true);
        if (IsHistoryNeutralChange(_project, _draft, _assets, nextProject, nextDraft, nextAssets)
            && ProjectPropertiesChanged(_project, nextProject))
        {
            _project.Properties = new(nextProject.Properties);
            _project.UserDefinedProperties = new(nextProject.UserDefinedProperties);
            _globalAssets = request.GlobalAssets;
            _preview = null;
            await WriteProjectMetadataDirectlyAsync(updateContentRevision: true).ConfigureAwait(false);
            return Version(true);
        }
        var oldProject = Decode<ProjectJSONStructure>(Encode(_project));
        _batch = new(request.BatchId, oldProject, _draft, _assets,
            _lastResources.Select(r => r.Clone()).ToList(), _lastResourceRevision,
            _current, _dirty, _renderDuration, _lastCommittedNodeId, _lastCommittedState?.DeepClone());
        try
        {
            SetDraft(request, validateLengths: true);
            _pendingChange = request.Change;
            CancelScheduledSave();
            await SaveCoreAsync(false, request.BatchId,
                rpcDomain: HistoryDomains.Batch, rpcOperation: "CommitBatch",
                snapshotReasonOverride: HistorySnapshotReasons.Batch).ConfigureAwait(false);
            _pendingChange = null;
            return Version(true);
        }
        catch
        {
            await RollbackBatchAsync(request.BatchId).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<EditingRevision> RollbackBatchAsync(Guid id)
    {
        RequireWritable();
        if (_batch is not { } batch || batch.Id != id) return Version();
        var storage = _storage!;
        _history!.DeleteSingleUncommittedNode(id);
        if (batch.Pointer is { } pointer && _history.HasDatabase)
            _history.RecordPointer(batch.Draft.SnapshotID, pointer.IsDirty);
        await storage.WriteProjectAsync(batch.Project).ConfigureAwait(false);
        _project = batch.Project;
        _draft = batch.Draft;
        _assets = batch.Assets;
        _lastResources = batch.Resources;
        _lastResourceRevision = batch.ResourceRevision;
        _current = batch.Pointer;
        _dirty = batch.Dirty;
        _renderDuration = batch.RenderDuration;
        _lastCommittedNodeId = batch.LastCommittedNodeId;
        _lastCommittedState = batch.LastCommittedState;
        _preview = null;
        _batch = null;
        _pendingChange = null;
        Advance();
        return Version(true);
    }

    internal Task<EditingRevision> FinalizeBatchAsync(Guid id)
    {
        RequireWritable();
        if (_batch?.Id != id) return Task.FromResult(Version());
        _batch = null;
        return Task.FromResult(Version());
    }
}
