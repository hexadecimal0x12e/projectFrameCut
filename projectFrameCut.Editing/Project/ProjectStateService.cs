using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService(string? expectedRoot, AssetLibraryService? assetLibrary = null,
    ProjectOpenLock? hostLock = null, bool restrictedFiles = false,
    EditingSessionRegistry? sessions = null, TimeSpan? disconnectLockGracePeriod = null)
{
    private ProjectOpenLock? _projectLock;
    private readonly bool _restrictedFiles = restrictedFiles;
    private readonly AssetLibraryService? _assetLibrary = assetLibrary;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal EditingSessionRegistry Sessions { get; } = sessions ?? new();
    internal ClipLockManager ClipLocks { get; } = new();
    internal TimeSpan DisconnectLockGracePeriod { get; set; } = disconnectLockGracePeriod ?? TimeSpan.FromSeconds(120);

    internal IReadOnlyList<AssetItem> Assets => _assets;
    internal string? ProjectRoot => _storage?.Root;

    private ProjectPersistenceService? _storage;
    private ProjectHistoryService? _history;
    private ProjectJSONStructure _project = null!;
    private DraftStructureJSON _draft = null!;
    private List<AssetItem> _assets = [];
    private List<AssetPathEntry> _globalAssets = [];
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
    private int _maximum = 8;
    private CancellationTokenSource? _scheduledSave;
    private CancellationTokenSource? _scheduledAutoSave;
    private EditingChange? _pendingChange;
    private RenderProjectStateResponse? _renderState;
    private BatchCheckpoint? _batch;

    private sealed record BatchCheckpoint(Guid Id, ProjectJSONStructure Project, DraftStructureJSON Draft,
        List<AssetItem> Assets, CurrentSnapshotRecord? Pointer, bool Dirty, uint? RenderDuration);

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
        var storage = new ProjectPersistenceService(root);
        var project = storage.ReadProject();
        if (project.ProjectUniqueId == Guid.Empty && !request.ReadOnly)
            project.ProjectUniqueId = _storage?.Root == root && _project.ProjectUniqueId != Guid.Empty ? _project.ProjectUniqueId : Guid.NewGuid();
        var history = new ProjectHistoryService(storage);
        history.Load();
        var pointers = storage.ReadPointers(out var invalidPointers);
        var saved = storage.TryReadTimeline(root);
        var needsRecovery = invalidPointers || !project.NormallyExited || pointers.FirstOrDefault()?.IsDirty == true || saved is null;
        var latest = default((DraftStructureJSON Draft, List<AssetItem> Assets)?);
        string? recoveredPath = null;
        bool needsChoice = false;

        if (needsRecovery || request.ConfirmRecovery)
        {
            foreach (var pointer in pointers)
            {
                var path = Path.Combine(storage.SlotsRoot, pointer.SlotName);
                latest = storage.TryReadTimeline(path, pointer.SnapshotID);
                if (latest is null) continue;
                recoveredPath = path;
                break;
            }
            needsChoice = needsRecovery && latest is null;
            if (latest is null)
            {
                foreach (var id in history.NewestFirst)
                {
                    var path = history.Find(id)!;
                    latest = storage.TryReadTimeline(path, id);
                    if (latest is null) continue;
                    recoveredPath = path;
                    break;
                }
            }
        }

        var selected = needsRecovery ? latest ?? saved : saved;
        if (request.ConfirmRecovery)
        {
            if (request.UseSavedTimeline)
            {
                selected = saved;
                recoveredPath = null;
            }
            else
            {
                recoveredPath = history.Find(request.RecoverySnapshotId);
                selected = recoveredPath is null ? null : storage.ReadTimeline(recoveredPath, request.RecoverySnapshotId);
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
        _sessionId = request.ResumeSessionId != Guid.Empty ? request.ResumeSessionId : Guid.NewGuid();
        _revision = request.ResumeSessionId != Guid.Empty && request.ResumeRevision > 0 ? request.ResumeRevision : 1;
        _contentRevision = _revision;
        _lastContentRevision = _revision;
        _lockRevision = 1;
        _resumedSession = request.ResumeSessionId != Guid.Empty;
        var currentPath = recoveredPath ?? history.Find(draft.SnapshotID);
        _current = currentPath is null ? null : ProjectSnapshotStore.CreateRecord(draft, Path.GetFileName(currentPath), _dirty);
        _project.LastSnapshotID = draft.SnapshotID;
        if (recoveredPath is not null) draft.ProjectSettings?.ApplyTo(_project);
        if (!_readOnly && (!needsChoice || request.ConfirmRecovery))
        {
            storage.MigrateLegacyProjectFile();
            if (_dirty && recoveredPath is not null)
                _current = await storage.WritePointerAsync(draft, Path.GetFileName(recoveredPath), true).ConfigureAwait(false);
        }

        EditingProjectState? Candidate((DraftStructureJSON Draft, List<AssetItem> Assets)? value) => value is { } candidate
            ? new() { TimelineJson = Encode(candidate.Draft), AssetsJson = Encode(candidate.Assets) } : null;
        return new()
        {
            State = GetState(), SavedTimeline = needsChoice ? Candidate(saved) : null, LatestSnapshot = needsChoice ? Candidate(latest) : null,
            NeedsRecoveryChoice = needsChoice && !request.ConfirmRecovery, Recovered = _dirty
        };
    }

    internal void Close()
    {
        CancelScheduledSave();
        Sessions.CancelAllTimers();
        ClipLocks.Clear();
        _projectAssetUploads.Clear();
        _pendingChange = null;
        _batch = null;
        _projectEditBatch = null;
        _completedProjectEditBatch = null;
        _storage = null;
        _assets = [];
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
        _maximum = 8;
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
        return new() { Locks = locks, Version = Version() };
    }

    internal void CheckClipLocks(EditingSessionRegistry.SessionRecord caller, CheckClipLocksRequest request)
    {
        RequireWritable();
        ClipLocks.EnsureCanMutate(caller, request.ClipIds, _draft, request.Creating);
    }

    internal async Task<ClipLockMutationResponse> ReleaseClipLocksAsync(EditingSessionRegistry.SessionRecord caller, ReleaseClipLocksRequest request)
    {
        RequireWritable();
        var (released, toRollback) = ClipLocks.Release(caller, request.ClipIds.Count == 0 ? null : request.ClipIds, request.Force, request.Rollback);
        if (released.Count > 0) _lockRevision++;
        if (request.Rollback)
        {
            if (toRollback.Count > 0)
            {
                ClipLocks.ApplyBaselines(_draft, toRollback);
                _preview = null;
                _dirty = ClipLocks.HasAnyDirtyLock || _scheduledSave is not null || _pendingChange is not null;
                Advance();
            }
            return new() { Locks = ClipLocks.List(), Version = Version(toRollback.Count > 0), SnapshotCommitted = false };
        }

        var dirtyReleased = released.Where(l => l.Dirty).ToList();
        if (dirtyReleased.Count == 0)
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };

        var committingIds = dirtyReleased.Select(l => l.ClipId).ToHashSet();
        var combinedChange = request.Change ?? BuildLockCommitChange(dirtyReleased, caller);
        await CommitUnlockedClipsAsync(committingIds, combinedChange).ConfigureAwait(false);
        return new() { Locks = ClipLocks.List(), Version = Version(true), SnapshotCommitted = true };
    }

    internal async Task<ClipLockMutationResponse> CommitAndReleaseSessionLocksAsync(Guid sessionId, EditingChange? change)
    {
        RequireProject();
        if (_readOnly)
        {
            if (ClipLocks.ReleaseAllForSession(sessionId, rollback: false).Count > 0) _lockRevision++;
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };
        }
        var released = ClipLocks.ReleaseAllForSession(sessionId, rollback: false);
        if (released.Count > 0) _lockRevision++;
        var dirtyReleased = released.Where(l => l.Dirty).ToList();
        if (dirtyReleased.Count == 0)
            return new() { Locks = ClipLocks.List(), Version = Version(), SnapshotCommitted = false };

        var committingIds = dirtyReleased.Select(l => l.ClipId).ToHashSet();
        var combinedChange = change ?? BuildLockCommitChange(dirtyReleased, Sessions.TryGet(sessionId) ?? Sessions.DefaultOwner);
        await CommitUnlockedClipsAsync(committingIds, combinedChange).ConfigureAwait(false);
        return new() { Locks = ClipLocks.List(), Version = Version(true), SnapshotCommitted = true };
    }

    internal bool RollbackAndReleaseSessionLocks(Guid sessionId)
    {
        bool hadLocks = ClipLocks.HeldBy(sessionId).Count > 0;
        if (_storage is null)
        {
            ClipLocks.ReleaseAllForSession(sessionId, rollback: false);
            if (hadLocks) _lockRevision++;
            return false;
        }
        var toRollback = ClipLocks.ReleaseAllForSession(sessionId, rollback: true);
        if (hadLocks) _lockRevision++;
        if (toRollback.Count == 0) return false;
        ClipLocks.ApplyBaselines(_draft, toRollback);
        _preview = null;
        _dirty = ClipLocks.HasAnyDirtyLock || _scheduledSave is not null || _pendingChange is not null;
        Advance();
        return true;
    }

    private async Task CommitUnlockedClipsAsync(IReadOnlySet<Guid> committingClipIds, EditingChange change)
    {
        var hadScheduledSave = _scheduledSave is not null;
        var hadScheduledAutoSave = _scheduledAutoSave is not null;
        var savedPendingChange = _pendingChange;
        CancelScheduledSave();
        _pendingChange = change;
        try
        {
            await SaveCoreAsync(noSlot: false, committingClipIds: committingClipIds, snapshotChangeOverride: change).ConfigureAwait(false);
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
            UserId = lastChange?.UserId ?? caller.SessionId,
            UserName = !string.IsNullOrWhiteSpace(lastChange?.UserName) ? lastChange.UserName : caller.DisplayName,
        };
    }

    private EditingRevision Version(bool changed = false) => new()
    {
        SessionId = _sessionId, Revision = _revision, SnapshotId = _draft.SnapshotID, IsDirty = _dirty, Changed = changed,
        ContentRevision = _contentRevision, Resumed = _resumedSession, LockRevision = _lockRevision
    };

    internal EditingRevision GetRevision()
    {
        RequireProject();
        RefreshGlobalAssetRevision();
        return Version();
    }

    internal EditingProjectState GetState(bool changed = false)
    {
        RequireProject();
        return new() { ProjectJson = Encode(_project), TimelineJson = Encode(_draft), AssetsJson = Encode(_assets), Version = Version(changed), ProjectRoot = _storage!.Root };
    }

    internal RenderProjectStateResponse GetRenderState(RenderProjectStateRequest request, CancellationToken ct)
    {
        RequireProject();
        RefreshGlobalAssetRevision();
        if ((!string.IsNullOrEmpty(request.ProjectRoot) && !string.Equals(_storage!.Root,
            ProjectOpenLock.Canonicalize(request.ProjectRoot), ProjectOpenLock.PathComparison))
            || request.SessionId != Guid.Empty && request.SessionId != _sessionId)
            throw new KeyNotFoundException("The editing session has changed.");
        if (_revision < request.MinimumRevision)
            throw new InvalidOperationException("The requested editing revision is unavailable.");
        bool unchanged = request.KnownRevision == _revision;
        if (unchanged && !request.IncludeMedia)
            return new() { SessionId = _sessionId, Revision = _revision };

        var (project, draft, assets) = _preview ?? (_project, _draft, _assets);
        var state = _renderState ??= BuildRenderState(project, draft, assets);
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

    private RenderProjectStateResponse BuildRenderState(ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets)
    {
        var clips = draft.Clips.Where(c => c.ClipType != ClipMode.MarkingClip
            || string.Equals(c.TypeName, "RenderOutputClip", StringComparison.Ordinal)).ToArray();
        var duration = (_preview is null ? _renderDuration : _previewDuration) ?? draft.Duration;
        var projectPaths = assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId))
            .ToDictionary(a => a.AssetId!,
                a => !string.IsNullOrWhiteSpace(a.Path) ? a.Path!
                    : !string.IsNullOrWhiteSpace(a.FilePayloadId) ? FilePayloadReference.CreatePath(a.FilePayloadId!) : string.Empty,
                StringComparer.Ordinal);
        var globalAssets = _globalAssets;
        if (_assetLibrary is not null)
            globalAssets = _assetLibrary.ReadGlobalAssets()
                .Where(a => !string.IsNullOrWhiteSpace(a.AssetId) && !string.IsNullOrWhiteSpace(a.Path))
                .Select(a => new AssetPathEntry { AssetId = a.AssetId!, Path = a.Path! })
                .Concat(globalAssets)
                .DistinctBy(a => a.AssetId, StringComparer.Ordinal)
                .ToList();
        return new()
        {
            SessionId = _sessionId, Revision = _revision, ProjectJson = Encode(project),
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

    private (ProjectJSONStructure Project, DraftStructureJSON Draft, List<AssetItem> Assets) DecodeDraft(ApplyDraftStateRequest request, bool validateLengths)
    {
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
        var project = string.IsNullOrEmpty(request.ProjectJson) ? _project : Decode<ProjectJSONStructure>(request.ProjectJson);
        var assets = Decode<List<AssetItem>>(request.AssetsJson);
        _ = assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!);
        project.SnapshotIDMapping = _project.SnapshotIDMapping;
        project.LastSnapshotID = _draft.SnapshotID;
        project.NormallyExited = _project.NormallyExited;
        if (_project.ProjectUniqueId != Guid.Empty && project.ProjectUniqueId == Guid.Empty)
            project.ProjectUniqueId = _project.ProjectUniqueId;
        if (_project.ProjectUniqueId != Guid.Empty && project.ProjectUniqueId != _project.ProjectUniqueId)
            throw new ArgumentException("The project ID cannot change.");
        _current?.CopyTo(draft);
        draft.SnapshotID = _draft.SnapshotID;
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
        _maximum = request.MaximumSaveSlot;
        _renderDuration = request.RenderDuration;
        _preview = null;
        Advance();
    }

    internal EditingRevision Apply(ApplyDraftStateRequest request, EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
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
        }
        (_project, _draft, _assets) = (project, draft, assets);
        _globalAssets = request.GlobalAssets;
        _maximum = request.MaximumSaveSlot;
        _renderDuration = request.RenderDuration;
        _preview = null;
        Advance();
        if (!request.NoSave)
        {
            if (lockValidation is not null && ClipLocks.ApplyPostEditTracking(effectiveCaller, lockValidation, _draft, request.Change))
                _lockRevision++;
            _dirty = true;
            if (lockValidation?.SuppressSnapshot != true)
            {
                if (!request.AutoSave) _pendingChange = request.Change;
                ScheduleSave(request.AutoSave);
            }
        }
        return Version(true);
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
                    await SaveCoreAsync(noSlot).ConfigureAwait(false);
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
            (_project, _draft, _assets) = (project, draft, assets);
            _globalAssets = state.GlobalAssets;
            _maximum = state.MaximumSaveSlot;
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
        EditingChange? snapshotChangeOverride = null)
    {
        var storage = _storage!;
        var history = _history!;
        var project = _project;
        var draft = ClipLocks.ProjectSnapshotDraft(_draft, committingClipIds);
        var previous = draft.SnapshotID;
        var previousPath = history.Find(previous);
        var create = !noSlot || _pendingChange is not null || previousPath is null;
        if (create && previousPath is not null && storage.TryReadTimeline(previousPath, previous) is { } saved)
        {
            static JsonNode? Content(DraftStructureJSON d) => System.Text.Json.JsonSerializer.SerializeToNode(new
            {
                d.ProjectSettings, d.Clips, d.SoundTracks, MutedTracks = (d.MutedTracks ?? []).Order(), d.Duration, d.AudioDuration
            }, Options);
            create = !JsonNode.DeepEquals(Content(draft), Content(saved.Draft))
                || !JsonNode.DeepEquals(System.Text.Json.JsonSerializer.SerializeToNode(_assets.OrderBy(a => a.AssetId), Options),
                    System.Text.Json.JsonSerializer.SerializeToNode(saved.Assets.OrderBy(a => a.AssetId), Options));
        }

        if (create)
        {
            draft.PreviousSnapshot = previous;
            draft.SnapshotID = requestedId == Guid.Empty ? Guid.NewGuid() : requestedId;
            draft.SavedAt = DateTime.Now;
            var changeToRecord = snapshotChangeOverride ?? _pendingChange;
            if (changeToRecord is { } change)
            {
                draft.ChangeReason = change.ChangeReason;
                draft.DetailedChangeReason = change.Detail;
                draft.Operator = (ClipChangeOperatorKind)change.Operator;
                draft.OperatorDetailName = change.OperatorName;
                draft.ChangedByUser = change.UserId;
                draft.ChangedByUserDisplayName = change.UserName;
            }
            var slot = storage.SlotPath(draft.SnapshotID);
            await storage.WriteTimelineAsync(slot, draft, _assets).ConfigureAwait(false);
            _current = await storage.WritePointerAsync(draft, Path.GetFileName(slot), true).ConfigureAwait(false);
            history.Add(slot, draft);
            ProjectHistoryService.Link(project, draft);
            // Preserve any uncommitted in-memory edits on still-locked clips.
            _draft.SnapshotID = draft.SnapshotID;
            _draft.PreviousSnapshot = draft.PreviousSnapshot;
            _draft.SavedAt = draft.SavedAt;
            if (changeToRecord is { } recorded)
            {
                _draft.ChangeReason = recorded.ChangeReason;
                _draft.DetailedChangeReason = recorded.Detail;
                _draft.Operator = (ClipChangeOperatorKind)recorded.Operator;
                _draft.OperatorDetailName = recorded.OperatorName;
                _draft.ChangedByUser = recorded.UserId;
                _draft.ChangedByUserDisplayName = recorded.UserName;
            }
        }

        project.LastSnapshotID = draft.SnapshotID;
        project.NormallyExited = noSlot && !ClipLocks.HasAnyDirtyLock;
        project.LastChanged = DateTime.Now;
        if (project.ProjectUniqueId == Guid.Empty) project.ProjectUniqueId = Guid.NewGuid();
        project.PluginUsed = draft.Clips.Select(c => c.FromPlugin)
            .Concat(draft.Clips.SelectMany(c => c.Effects?.Select(e => e.FromPlugin) ?? []))
            .Concat(draft.Clips.SelectMany(c => c.EffectProviders?.Select(e => e.FromPlugin) ?? []))
            .Where(id => !string.IsNullOrEmpty(id) && !id.StartsWith("projectFrameCut.Render.", StringComparison.Ordinal))
            .Distinct().ToList();
        if (noSlot) await storage.WriteTimelineAsync(storage.Root, draft, _assets).ConfigureAwait(false);
        await storage.WriteProjectAsync(project).ConfigureAwait(false);
        if (noSlot && _current is not null)
            _current = await storage.WritePointerAsync(draft, _current.SlotName, ClipLocks.HasAnyDirtyLock).ConfigureAwait(false);
        _dirty = !noSlot || ClipLocks.HasAnyDirtyLock;
        Advance(contentChanged: false);
        if (create && requestedId == Guid.Empty) await PruneAsync().ConfigureAwait(false);
    }

    internal HistoryGraphResponse GetHistory()
    {
        RequireProject();
        return _history!.GetGraph(_project, _draft.SnapshotID);
    }

    internal async Task<EditingRevision> NavigateAsync(EditingOperation operation, Guid snapshotId,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        RequireMaster(effectiveCaller, "navigate project history");
        if (ClipLocks.HasAnyLock) throw ClipLocks.CreateAnyLockConflictException("navigate project history");
        if (_batch is not null) throw new InvalidOperationException("An editing batch is being committed.");
        var history = _history!;
        var current = _draft.SnapshotID;
        if (operation == EditingOperation.Undo) snapshotId = history.Previous(_project, current);
        if (operation == EditingOperation.Redo) snapshotId = history.Next(_project, current);
        if (snapshotId == Guid.Empty && operation == EditingOperation.RestoreSnapshot)
            throw new ArgumentException("SnapshotId is required.");
        if (snapshotId == Guid.Empty || snapshotId == current) return Version();
        var path = history.Find(snapshotId) ?? throw new KeyNotFoundException("Project history snapshot not found.");
        var (draft, assets) = _storage!.ReadTimeline(path, snapshotId);
        if (!_readOnly)
            _current = await _storage.WritePointerAsync(draft, Path.GetFileName(path), true).ConfigureAwait(false);
        else
            _current = ProjectSnapshotStore.CreateRecord(draft, Path.GetFileName(path), false);
        CancelScheduledSave();
        _pendingChange = null;
        draft.ProjectSettings?.ApplyTo(_project);
        _project.LastSnapshotID = snapshotId;
        _project.NormallyExited = false;
        _draft = draft;
        _assets = assets;
        _preview = null;
        _renderDuration = null;
        _dirty = !_readOnly;
        Advance();
        return Version(true);
    }

    private HashSet<Guid> ProtectedSnapshots() =>
        _storage!.ReadPointers(out _).Select(r => r.SnapshotID).Append(_draft.SnapshotID).ToHashSet();

    internal async Task<EditingRevision> DeleteSnapshotsAsync(EditingSnapshotRequest request,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireWritable();
        RequireMaster(caller ?? Sessions.DefaultOwner, "delete snapshots");
        if (_batch is not null) throw new InvalidOperationException("An editing batch is being committed.");
        var ids = request.SnapshotIds.Count == 0 ? new[] { request.SnapshotId } : request.SnapshotIds.Distinct().ToArray();
        var mapping = _project.SnapshotIDMapping;
        if (ids.Contains(_draft.SnapshotID)) throw new ArgumentException("The current snapshot cannot be deleted.");
        var history = _history!;
        var storage = _storage!;
        foreach (var id in ids)
        {
            if (!mapping.TryGetValue(id, out var entry)) continue;
            foreach (var next in entry.Next.ToArray())
            {
                if (!mapping.TryGetValue(next, out var child)) continue;
                if (history.Find(next) is { } path)
                {
                    var draft = Read<DraftStructureJSON>(Path.Combine(path, "timeline.json"));
                    draft.PreviousSnapshot = entry.Previous;
                    await WriteAsync(Path.Combine(path, "timeline.json"), draft).ConfigureAwait(false);
                    history.Add(path, draft);
                    if (next == _draft.SnapshotID)
                    {
                        _draft.PreviousSnapshot = entry.Previous;
                        if (_current is not null)
                            _current = await storage.WritePointerAsync(_draft, _current.SlotName, _dirty).ConfigureAwait(false);
                    }
                }
                mapping[next] = child with { Previous = entry.Previous };
                if (mapping.TryGetValue(entry.Previous, out var parent) && !parent.Next.Contains(next))
                    parent.Next.Add(next);
            }
            history.Delete(_project, id);
        }
        await storage.WriteMappingAsync(_project).ConfigureAwait(false);
        return Version(true);
    }

    private async Task PruneAsync()
    {
        _history!.Prune(_project, ProtectedSnapshots(), _maximum);
        await _storage!.WriteMappingAsync(_project).ConfigureAwait(false);
    }

    internal async Task<EditingProjectState> BeginBatchAsync(Guid id)
    {
        RequireWritable();
        if (id == Guid.Empty || _batch is not null || _project.SnapshotIDMapping.ContainsKey(id) || Directory.Exists(_storage!.SlotPath(id)))
            throw new ArgumentException("Use a new batch ID.");
        await SaveAsync(new() { PendingOnly = true }).ConfigureAwait(false);
        return GetState();
    }

    internal async Task PrepareBatchAsync(EditingSnapshotRequest request)
    {
        RequireWritable();
        if (_history!.Find(request.SnapshotId) is not { } path) return;
        var (draft, _) = _storage!.ReadTimeline(path, request.SnapshotId);
        if (draft.ProjectSettings is not null || string.IsNullOrEmpty(request.ProjectSettingsJson) || request.ProjectSettingsJson == "null") return;
        draft.ProjectSettings = Decode<ProjectSettingsSnapshot>(request.ProjectSettingsJson);
        await WriteAsync(Path.Combine(path, "timeline.json"), draft).ConfigureAwait(false);
    }

    internal async Task<EditingRevision> CommitBatchAsync(ApplyDraftStateRequest request)
    {
        RequireWritable();
        if (_batch?.Id == request.BatchId) return Version();
        if (request.BatchId == Guid.Empty || _batch is not null || _project.SnapshotIDMapping.ContainsKey(request.BatchId))
            throw new ArgumentException("Invalid editing batch.");
        var oldProject = Decode<ProjectJSONStructure>(Encode(_project));
        oldProject.SnapshotIDMapping = Decode<Dictionary<Guid, ProjectJSONStructure.SnapshotIDMappingStructure>>(Encode(_project.SnapshotIDMapping));
        _batch = new(request.BatchId, oldProject, _draft, _assets, _current, _dirty, _renderDuration);
        try
        {
            SetDraft(request, validateLengths: true);
            _pendingChange = request.Change;
            CancelScheduledSave();
            await SaveCoreAsync(false, request.BatchId).ConfigureAwait(false);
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
        if (batch.Pointer is { } pointer)
            await storage.WritePointerAsync(batch.Draft, pointer.SlotName, pointer.IsDirty).ConfigureAwait(false);
        await storage.WriteProjectAsync(batch.Project).ConfigureAwait(false);
        _history!.Delete(_project, id);
        ProjectPersistenceService.DeleteSlot(storage.SlotPath(id));
        _project = batch.Project;
        _draft = batch.Draft;
        _assets = batch.Assets;
        _current = batch.Pointer;
        _dirty = batch.Dirty;
        _renderDuration = batch.RenderDuration;
        _preview = null;
        _batch = null;
        _pendingChange = null;
        Advance();
        return Version(true);
    }

    internal async Task<EditingRevision> FinalizeBatchAsync(Guid id)
    {
        RequireWritable();
        if (_batch?.Id != id) return Version();
        _batch = null;
        await PruneAsync().ConfigureAwait(false);
        return Version();
    }
}
