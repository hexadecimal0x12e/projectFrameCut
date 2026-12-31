using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Workspace.Modules;
using projectFrameCut.DraftStuff;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut;

public partial class DraftPage
{
    private Guid _currentEditingSessionId;
    private readonly Dictionary<Guid, ClipLockInfo> _clipLocks = [];
    private long _knownLockRevision = -1;
    private bool _clipLocksLoaded;
    private readonly HashSet<Guid> _pendingLockOperations = [];
    private readonly SemaphoreSlim _clipLockRefreshGate = new(1, 1);
    private readonly HashSet<Guid> _knownServerClipIds = [];
    private readonly Dictionary<Guid, string> _knownServerClipJsons = [];
    private readonly object _knownServerClipsGate = new();

    internal bool IsSessionSlave => EditingClient is not null && SessionRole == EditingSessionRole.Slave;

    internal ClipLockInfo? GetClipLock(Guid clipId)
    {
        if (clipId == Guid.Empty) return null;
        if (_clipLocks.TryGetValue(clipId, out var direct)) return direct;
        if (Clips.TryGetValue(clipId, out var clip)
            && SoundTrackMetadata.ReadBool(clip.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)
            && clip.ExtraData.TryGetValue(SoundTrackMetadata.SourceClipIdKey, out var rawSourceId)
            && Guid.TryParse(rawSourceId?.ToString(), out var parentVideoId)
            && parentVideoId != Guid.Empty
            && _clipLocks.TryGetValue(parentVideoId, out var parentLock))
        {
            return parentLock;
        }
        return null;
    }

    internal bool IsClipLockedByCurrentSession(ClipLockInfo? lockInfo)
        => lockInfo is not null && _currentEditingSessionId != Guid.Empty && lockInfo.OwnerSessionId == _currentEditingSessionId;

    internal bool IsClipLockedByCurrentSession(Guid clipId)
        => IsClipLockedByCurrentSession(GetClipLock(clipId));

    internal bool IsClipLockedByOtherSession(Guid clipId, out ClipLockInfo? lockInfo)
    {
        lockInfo = GetClipLock(clipId);
        return lockInfo is not null && !IsClipLockedByCurrentSession(lockInfo);
    }

    internal bool RequiresLockToEditClip(Guid clipId)
        => IsSessionSlave && !IsClipLockedByCurrentSession(clipId) && !IsClipLockedByOtherSession(clipId, out _);

    internal bool CanSessionEditClip(Guid clipId)
    {
        if (IsReadonly) return false;
        if (IsClipLockedByOtherSession(clipId, out _)) return false;
        if (IsSessionSlave) return IsClipLockedByCurrentSession(clipId);
        return true;
    }

    internal void ShowClipLockBlockedStatus(Guid clipId)
    {
        if (IsClipLockedByOtherSession(clipId, out var otherLock) && otherLock is not null)
            SetStatusText(Localized.DraftPage_ClipLock_LockedByOther(FormatLockOwner(otherLock)));
        else if (RequiresLockToEditClip(clipId))
            SetStatusText(Localized.DraftPage_ClipLock_CannotEditUnlocked);
    }

    internal static string FormatLockOwner(ClipLockInfo info)
    {
        var role = info.OwnerRole switch
        {
            EditingSessionRole.Owner => Localized.DraftSettingPage_Sessions_Role_Owner,
            EditingSessionRole.Master => Localized.DraftSettingPage_Sessions_Role_Master,
            EditingSessionRole.Slave => Localized.DraftSettingPage_Sessions_Role_Slave,
            _ => info.OwnerRole.ToString()
        };
        var name = string.IsNullOrWhiteSpace(info.OwnerDisplayName)
            ? (string.IsNullOrWhiteSpace(info.OwnerClientId) ? info.OwnerSessionId.ToString("N")[..8] : info.OwnerClientId)
            : info.OwnerDisplayName;
        return $"{name} ({role})";
    }

    private async Task EnsureEditingSessionIdentityAsync(EditingClient editing, CancellationToken ct)
    {
        if (_currentEditingSessionId != Guid.Empty) return;
        if (_remoteProjectSession?.SessionInfo is { SessionId: var id } && id != Guid.Empty)
        {
            _currentEditingSessionId = id;
            return;
        }
        try
        {
            var info = await editing.GetSessionInfoAsync(ct).ConfigureAwait(false);
            if (info.SessionId != Guid.Empty)
                _currentEditingSessionId = info.SessionId;
        }
        catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported)
        {
        }
    }

    internal void SeedKnownServerClips(IEnumerable<Guid> clipIds)
    {
        lock (_knownServerClipsGate)
        {
            _knownServerClipIds.Clear();
            _knownServerClipJsons.Clear();
            foreach (var id in clipIds)
                if (id != Guid.Empty)
                    _knownServerClipIds.Add(id);
        }
    }

    internal bool HasDirtySelfClipLock()
        => _clipLocks.Values.Any(l => IsClipLockedByCurrentSession(l) && l.Dirty);

    internal List<Guid> ComputeScopedClipIdsForSlave(DraftStructureJSON draft, ClipUpdateEventArgs? change)
    {
        var scoped = new HashSet<Guid>();
        var targetId = change?.SourceId ?? change?.ChangedClipID;
        bool hasExplicitTarget = targetId is Guid tid && tid != Guid.Empty;

        HashSet<Guid> knownServer;
        lock (_knownServerClipsGate)
            knownServer = [.. _knownServerClipIds];

        var selfLocked = _clipLocks.Values
            .Where(IsClipLockedByCurrentSession)
            .Select(l => l.ClipId)
            .ToHashSet();

        if (hasExplicitTarget)
        {
            scoped.Add(targetId!.Value);
            foreach (var clip in draft.Clips)
            {
                if (clip.Id == targetId.Value && Guid.TryParse(clip.BindedSoundTrack, out var aid) && aid != Guid.Empty)
                    scoped.Add(aid);
                else if (selfLocked.Contains(clip.Id) && !knownServer.Contains(clip.Id))
                    scoped.Add(clip.Id);
            }
            foreach (var clip in draft.Clips)
            {
                if (!knownServer.Contains(clip.Id))
                    scoped.Add(clip.Id);
            }
            return scoped.ToList();
        }

        foreach (var id in selfLocked)
            scoped.Add(id);
        foreach (var clip in draft.Clips)
        {
            if (!knownServer.Contains(clip.Id))
                scoped.Add(clip.Id);
        }
        foreach (var audio in draft.SoundTracks)
        {
            if (Guid.TryParse(audio.Id, out var aid) && aid != Guid.Empty && !knownServer.Contains(aid))
                scoped.Add(aid);
        }
        return scoped.ToList();
    }

    internal void RecordKnownServerClipIds(IEnumerable<Guid> clipIds)
    {
        lock (_knownServerClipsGate)
        {
            foreach (var id in clipIds)
                if (id != Guid.Empty)
                    _knownServerClipIds.Add(id);
        }
    }

    internal async Task MergeRemoteChangesInPlaceAsync(RemoteProjectSession session, EditingRevision latest)
    {
        if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
        if (Volatile.Read(ref _activeEditingMutations) > 0 || saveLocker.CurrentCount == 0) return;

        EditingProjectState state;
        ClipLockListResponse? lockList = null;
        try
        {
            await EnsureEditingSessionIdentityAsync(session.Editing, CancellationToken.None).ConfigureAwait(false);
            state = await session.Editing.GetProjectStateAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                lockList = await session.Editing.GetClipLocksAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported)
            {
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Fetch remote project state for in-place Slave merge", this);
            return;
        }

        var serverDraft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
        var serverProject = JsonSerializer.Deserialize<ProjectJSONStructure>(state.ProjectJson, savingOpts)!;
        var serverAssets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;

        await Dispatcher.DispatchAsync(async () =>
        {
            if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
            if (Volatile.Read(ref _activeEditingMutations) > 0 || saveLocker.CurrentCount == 0) return;
            if (GetEditingVersion() is { } current && !EditingRevision.HasExternalContentChange(current, state.Version)) return;

            if (lockList is not null)
                ApplyClipLocksSnapshot(lockList.Locks, state.Version?.LockRevision);

            var selfLockedIds = _clipLocks.Values
                .Where(IsClipLockedByCurrentSession)
                .Select(l => l.ClipId)
                .ToHashSet();

            var serverClipsById = serverDraft.Clips.ToDictionary(c => c.Id);
            var serverAudioIds = new HashSet<Guid>();
            var serverAudioById = new Dictionary<Guid, SoundtrackDTO>();
            foreach (var track in serverDraft.SoundTracks)
            {
                if (Guid.TryParse(track.Id, out var aid) && aid != Guid.Empty)
                {
                    serverAudioIds.Add(aid);
                    serverAudioById[aid] = track;
                }
            }

            Dictionary<Guid, string> prevKnownJsons;
            lock (_knownServerClipsGate)
                prevKnownJsons = new Dictionary<Guid, string>(_knownServerClipJsons);

            var nextKnownIds = new HashSet<Guid>(serverClipsById.Keys);
            nextKnownIds.UnionWith(serverAudioIds);
            var nextKnownJsons = new Dictionary<Guid, string>(serverClipsById.Count + serverAudioById.Count);

            bool visualChanged = false;
            bool selectedTouched = false;
            Guid? selectedId = _selected?.Id;

            // Remove deleted foreign clips (never touch clips locked by this Slave).
            foreach (var existing in Clips.Values.ToArray())
            {
                if (existing.IsGhost || existing.IsShadow) continue;
                if (selfLockedIds.Contains(existing.Id)) continue;
                if (serverClipsById.ContainsKey(existing.Id) || serverAudioIds.Contains(existing.Id)) continue;

                RemoveClipFromTracks(existing);
                Clips.TryRemove(existing.Id, out _);
                if (selectedId == existing.Id) selectedTouched = true;
                visualChanged = true;
            }

            // Add or update changed foreign clips in place.
            foreach (var dto in serverDraft.Clips)
            {
                var serialized = JsonSerializer.Serialize(dto, savingOpts);
                nextKnownJsons[dto.Id] = serialized;

                if (selfLockedIds.Contains(dto.Id))
                    continue;

                bool exists = Clips.TryGetValue(dto.Id, out var existing);
                bool changed = !exists;
                if (exists)
                {
                    if (prevKnownJsons.TryGetValue(dto.Id, out var prevJson))
                        changed = !string.Equals(prevJson, serialized, StringComparison.Ordinal);
                    else
                        changed = !ClipMatchesSummary(existing!, dto);
                }

                if (!changed) continue;

                if (exists && existing is not null)
                {
                    RemoveClipFromTracks(existing);
                    Clips.TryRemove(dto.Id, out _);
                }

                var singleDraft = new DraftStructureJSON
                {
                    Clips = [dto],
                    SoundTracks = [],
                    ProjectSettings = serverDraft.ProjectSettings,
                };
                var (imported, _) = DraftImportAndExportHelper.ImportFromJSON(singleDraft, serverProject);
                if (imported.TryGetValue(dto.Id, out var updated))
                {
                    int trackIndex = updated.origTrack ?? (int)dto.LayerIndex;
                    if (!Tracks.ContainsKey(trackIndex)) AddATrack(trackIndex);
                    Clips[updated.Id] = updated;
                    RegisterClip(updated, false);
                    AddAClip(updated, false);
                    if (selectedId == updated.Id) selectedTouched = true;
                    visualChanged = true;
                }
            }

            // Add or update changed foreign soundtracks in place.
            foreach (var (aid, trackDto) in serverAudioById)
            {
                var serialized = JsonSerializer.Serialize(trackDto, savingOpts);
                nextKnownJsons[aid] = serialized;

                if (selfLockedIds.Contains(aid))
                    continue;

                bool exists = Clips.TryGetValue(aid, out var existing);
                bool changed = !exists;
                if (exists)
                {
                    if (prevKnownJsons.TryGetValue(aid, out var prevJson))
                        changed = !string.Equals(prevJson, serialized, StringComparison.Ordinal);
                    else
                        changed = existing!.DisplayName != trackDto.Name
                            || existing.origTrack != (int)trackDto.LayerIndex
                            || existing.lengthInFrame != trackDto.Duration;
                }

                if (!changed) continue;

                if (exists && existing is not null)
                {
                    RemoveClipFromTracks(existing);
                    Clips.TryRemove(aid, out _);
                }

                var singleDraft = new DraftStructureJSON
                {
                    Clips = [],
                    SoundTracks = [trackDto],
                    ProjectSettings = serverDraft.ProjectSettings,
                };
                var (imported, _) = DraftImportAndExportHelper.ImportFromJSON(singleDraft, serverProject);
                if (imported.TryGetValue(aid, out var updated))
                {
                    int trackIndex = updated.origTrack ?? (int)trackDto.LayerIndex;
                    if (!Tracks.ContainsKey(trackIndex)) AddATrack(trackIndex);
                    Clips[updated.Id] = updated;
                    RegisterClip(updated, false);
                    AddAClip(updated, false);
                    if (selectedId == updated.Id) selectedTouched = true;
                    visualChanged = true;
                }
            }

            lock (_knownServerClipsGate)
            {
                _knownServerClipIds.Clear();
                foreach (var id in nextKnownIds) _knownServerClipIds.Add(id);
                _knownServerClipJsons.Clear();
                foreach (var (id, json) in nextKnownJsons) _knownServerClipJsons[id] = json;
            }

            Assets = new System.Collections.Concurrent.ConcurrentDictionary<string, AssetItem>(
                serverAssets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!));
            ClipEditor.SetAssets(Assets);
            _workspace.GetModule<AssetModule>().Reset(Assets.Values);

            string? prevAnnotations = ProjectInfo.Properties.GetValueOrDefault(ProjectAnnotations.PropertyKey);
            string? nextAnnotations = serverProject.Properties.GetValueOrDefault(ProjectAnnotations.PropertyKey);
            bool annotationsChanged = !string.Equals(prevAnnotations, nextAnnotations, StringComparison.Ordinal);
            bool frameRateChanged = serverProject.TargetFrameRate != ProjectInfo.TargetFrameRate;
            ProjectInfo.LastChanged = serverProject.LastChanged;
            ProjectInfo.NormallyExited = serverProject.NormallyExited;
            ProjectInfo.PluginUsed = serverProject.PluginUsed;
            ProjectSettingsSnapshot.Capture(serverProject).ApplyTo(ProjectInfo);
            ProjectInfo.Properties = new(serverProject.Properties);
            ProjectInfo.UserDefinedProperties = new(serverProject.UserDefinedProperties);
            if (frameRateChanged) SecondsPerFrame = 1d / Math.Max(1, serverProject.TargetFrameRate);
            previewer.ProjectJson = state.ProjectJson;

            if (annotationsChanged)
            {
                foreach (var annotation in ReadAnnotations())
                    if (!Tracks.ContainsKey(annotation.TrackId)) AddATrack(annotation.TrackId);
            }

            if (visualChanged)
            {
                RestoreMutedTracks(serverDraft);
                NormalizeLoadedClipFrameSemantics();
                await UpdateAdjacencyForTrack();
                UpdateTimelineWidth();
                await ClipEditor.UpdateClips(Clips, updateVisuals: false);
                ApplyAllClipLockVisuals();
                if (selectedTouched && selectedId is { } sid && !selfLockedIds.Contains(sid))
                    await RefreshRestoredSelectionAsync(refreshPreview: false);
            }
            else
            {
                if (annotationsChanged || frameRateChanged)
                    UpdateTimelineWidth();
                ApplyAllClipLockVisuals();
            }

            if (state.Version is not null)
                InitializeEditingVersion(state.Version);
            if (!HasDirtySelfClipLock())
                _workspace.GetModule<ProjectModule>().MarkClean();
            MarkHistoryPanelDirty();
        });
    }

    private void RemoveClipFromTracks(ClipElementUI clip)
    {
        foreach (var track in Tracks.Values)
            track.Children.Remove(clip.Clip);
    }

    private bool ClipMatchesSummary(ClipElementUI existing, ClipDraftDTO dto)
    {
        var range = GetClipFrameRange(existing);
        return string.Equals(existing.DisplayName, dto.Name, StringComparison.Ordinal)
            && existing.origTrack == (int)dto.LayerIndex
            && range.Start == dto.StartFrame
            && range.Duration == dto.Duration
            && existing.relativeStartFrame == dto.RelativeStartFrame
            && existing.TargetX == dto.TargetX
            && existing.TargetY == dto.TargetY
            && existing.TargetWidth == dto.TargetWidth
            && existing.TargetHeight == dto.TargetHeight
            && Math.Abs(existing.Rotation - dto.Rotation) < 0.0001f
            && Math.Abs(existing.Opacity - dto.Opacity) < 0.0001f
            && string.Equals(existing.SourcePath, dto.FilePath, StringComparison.Ordinal);
    }

    internal async Task RefreshClipLocksAsync(long? observedLockRevision = null, CancellationToken ct = default)
    {
        if (AlreadyDisappeared || ProjectEditing is not { } editing) return;
        await _clipLockRefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (AlreadyDisappeared) return;
            await EnsureEditingSessionIdentityAsync(editing, ct).ConfigureAwait(false);
            ClipLockListResponse response;
            try
            {
                response = await editing.GetClipLocksAsync(ct).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported)
            {
                return;
            }
            if (AlreadyDisappeared) return;
            await Dispatcher.DispatchAsync(() => ApplyClipLocksSnapshot(response.Locks, observedLockRevision));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!AlreadyDisappeared) Log(ex, "Refresh clip locks", this);
        }
        finally
        {
            _clipLockRefreshGate.Release();
        }
    }

    private void ApplyClipLocksSnapshot(IReadOnlyList<ClipLockInfo> locks, long? observedLockRevision)
    {
        if (AlreadyDisappeared) return;

        bool firstLoad = !_clipLocksLoaded;
        var previous = new Dictionary<Guid, ClipLockInfo>(_clipLocks);
        var next = new Dictionary<Guid, ClipLockInfo>(locks.Count);
        foreach (var info in locks)
        {
            if (info.ClipId != Guid.Empty)
                next[info.ClipId] = info;
        }

        Guid? selectedId = _selected?.Id;
        static (bool IsLocked, Guid OwnerSessionId, bool IsSelf, bool Dirty, string OwnerText) LockState(ClipLockInfo? info, Guid selfId)
            => info is null
                ? (false, Guid.Empty, false, false, string.Empty)
                : (true, info.OwnerSessionId, selfId != Guid.Empty && info.OwnerSessionId == selfId, info.Dirty, FormatLockOwner(info));

        ClipLockInfo? Lookup(Dictionary<Guid, ClipLockInfo> map, Guid clipId)
        {
            if (clipId == Guid.Empty) return null;
            if (map.TryGetValue(clipId, out var direct)) return direct;
            if (Clips.TryGetValue(clipId, out var clip)
                && SoundTrackMetadata.ReadBool(clip.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)
                && clip.ExtraData.TryGetValue(SoundTrackMetadata.SourceClipIdKey, out var rawSourceId)
                && Guid.TryParse(rawSourceId?.ToString(), out var parentVideoId)
                && parentVideoId != Guid.Empty
                && map.TryGetValue(parentVideoId, out var parentLock))
            {
                return parentLock;
            }
            return null;
        }

        bool selectedLockChanged = false;
        if (selectedId is { } selId)
        {
            var prevSel = LockState(Lookup(previous, selId), _currentEditingSessionId);
            var nextSel = LockState(Lookup(next, selId), _currentEditingSessionId);
            selectedLockChanged = prevSel != nextSel || (firstLoad && (IsSessionSlave || nextSel.IsLocked));
        }

        _clipLocks.Clear();
        foreach (var (k, v) in next)
            _clipLocks[k] = v;

        _clipLocksLoaded = true;
        if (observedLockRevision is { } rev && rev > 0)
            _knownLockRevision = rev;

        if (firstLoad)
        {
            ApplyAllClipLockVisuals();
        }
        else
        {
            var affected = previous.Keys.Union(next.Keys).ToHashSet();
            foreach (var clip in Clips.Values)
            {
                if (clip.IsGhost || clip.IsShadow) continue;
                bool touched = affected.Contains(clip.Id);
                if (!touched
                    && SoundTrackMetadata.ReadBool(clip.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)
                    && clip.ExtraData.TryGetValue(SoundTrackMetadata.SourceClipIdKey, out var rawSourceId)
                    && Guid.TryParse(rawSourceId?.ToString(), out var parentId)
                    && affected.Contains(parentId))
                {
                    touched = true;
                }
                if (touched)
                {
                    var prevState = LockState(Lookup(previous, clip.Id), _currentEditingSessionId);
                    var nextState = LockState(Lookup(next, clip.Id), _currentEditingSessionId);
                    if (prevState != nextState)
                        ApplyClipLockVisual(clip);
                }
            }
        }

        if (selectedLockChanged && _selected is not null)
        {
            _ = RefreshSelectionUiAsync(refreshPreview: false);
        }
    }

    internal void ApplyAllClipLockVisuals()
    {
        foreach (var clip in Clips.Values)
        {
            if (clip.IsGhost || clip.IsShadow) continue;
            ApplyClipLockVisual(clip);
        }
    }

    internal void ApplyClipLockVisual(ClipElementUI clip)
    {
        if (clip.IsGhost || clip.IsShadow) return;
        var lockInfo = GetClipLock(clip.Id);
        if (lockInfo is null)
        {
            clip.ApplyClipLockIndicator(false, false, null);
            return;
        }
        bool isSelf = IsClipLockedByCurrentSession(lockInfo);
        clip.ApplyClipLockIndicator(true, isSelf, FormatLockOwner(lockInfo));
    }

    internal async Task AcquireClipLockAsync(ClipElementUI clip)
    {
        if (AlreadyDisappeared || ProjectEditing is not { } editing) return;
        if (!_pendingLockOperations.Add(clip.Id)) return;
        SetStatusText(Localized.DraftPage_ClipLock_Acquiring);
        try
        {
            await EnsureEditingSessionIdentityAsync(editing, CancellationToken.None);
            var response = await editing.AcquireClipLocksAsync(new()
            {
                ClipIds = [clip.Id],
                Reason = $"Edit {clip.DisplayName}"
            });
            await RefreshClipLocksAsync(response.Version?.LockRevision);
            if (_selected?.Id == clip.Id)
            {
                await RefreshSelectionUiAsync(refreshPreview: false);
            }
            SetStatusText(Localized.DraftPage_ClipLock_LockedBySelf);
            SetStateOK();
        }
        catch (RenderRpcException ex)
        {
            Log(ex, $"Acquire clip lock for {clip.Id}", this);
            await RefreshClipLocksAsync();
            SetStateFail(ex.Message);
            await DisplayAlertAsync(Localized._Warn, ex.Message, Localized._OK);
        }
        catch (Exception ex)
        {
            Log(ex, $"Acquire clip lock for {clip.Id}", this);
            SetStateFail(Localized._ExceptionTemplate(ex));
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally
        {
            _pendingLockOperations.Remove(clip.Id);
        }
    }

    internal async Task ReleaseClipLockAsync(ClipElementUI clip, bool? rollbackOverride = null)
    {
        if (AlreadyDisappeared || ProjectEditing is not { } editing) return;
        var lockInfo = GetClipLock(clip.Id);
        if (lockInfo is null || !IsClipLockedByCurrentSession(lockInfo)) return;
        if (!_pendingLockOperations.Add(lockInfo.ClipId)) return;

        bool rollback = rollbackOverride ?? false;
        try
        {
            if (rollbackOverride is null && lockInfo.Dirty)
            {
                var commitChoice = Localized.DraftSettingPage_Sessions_CommitAndUnlock;
                var rollbackChoice = Localized.DraftSettingPage_Sessions_RollbackAndUnlock;
                var choice = await DisplayActionSheetAsync(
                    Localized.DraftPage_ClipLock_ReleasePrompt(clip.DisplayName),
                    Localized._Cancel, null, commitChoice, rollbackChoice);
                if (choice == commitChoice) rollback = false;
                else if (choice == rollbackChoice) rollback = true;
                else return;
            }

            ClipLockMutationResponse response;
            using (BeginLocalEditingMutation())
            {
                response = await editing.ReleaseClipLocksAsync(new()
                {
                    ClipIds = [lockInfo.ClipId],
                    Force = false,
                    Rollback = rollback
                });
                if (response.Version is { } version && !(rollback && lockInfo.Dirty))
                {
                    InitializeEditingVersion(version);
                }
            }

            if (rollback && lockInfo.Dirty)
            {
                if (IsRemoteProject)
                {
                    await SyncRemoteProjectFromServerAsync();
                    return;
                }
                var state = await editing.GetProjectStateAsync();
                var draft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
                var project = JsonSerializer.Deserialize<ProjectJSONStructure>(state.ProjectJson, savingOpts)!;
                var assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;
                var tracks = draft.Clips.Select(c => (int)c.LayerIndex)
                    .Concat(draft.SoundTracks.Select(t => (int)t.LayerIndex)).ToHashSet();
                await ApplyGuiBatchDataToUiAsync(draft, project,
                    assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!), tracks);
                InitializeEditingVersion(state.Version);
                await RefreshPreviewFromCurrentProviderAsync();
            }

            await RefreshClipLocksAsync(response.Version?.LockRevision);
            if (IsSessionSlave && !HasDirtySelfClipLock())
                _workspace.GetModule<ProjectModule>().MarkClean();
            if (_selected?.Id == clip.Id)
            {
                await RefreshSelectionUiAsync(refreshPreview: false);
            }
            SetStateOK();
        }
        catch (Exception ex)
        {
            Log(ex, $"Release clip lock for {lockInfo.ClipId}", this);
            await RefreshClipLocksAsync();
            SetStateFail(Localized._ExceptionTemplate(ex));
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally
        {
            _pendingLockOperations.Remove(lockInfo.ClipId);
        }
    }

    internal async Task<View> BuildPropertyPanelOrLockPlaceholderAsync(ClipElementUI clip, string? selectedTab = null)
    {
        if (IsClipLockedByOtherSession(clip.Id, out var otherLock) && otherLock is not null)
        {
            return CreateLockedByOtherPlaceholder(clip, otherLock);
        }
        if (RequiresLockToEditClip(clip.Id))
        {
            return CreateSlaveAcquireLockPlaceholder(clip);
        }
        return await BuildPropertyPanel(clip, selectedTab);
    }

    private static View CreateLockedByOtherPlaceholder(ClipElementUI clip, ClipLockInfo otherLock)
    {
        return new Border
        {
            BackgroundColor = Color.FromArgb("#22808080"),
            StrokeThickness = 0,
            Opacity = 0.78,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            Content = new VerticalStackLayout
            {
                Spacing = 10,
                Padding = new Thickness(20),
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label
                    {
                        Text = "\ue897",
                        FontFamily = "Icons",
                        FontSize = 36,
                        TextColor = Colors.Gray,
                        HorizontalOptions = LayoutOptions.Center
                    },
                    new Label
                    {
                        Text = clip.DisplayName,
                        FontSize = 15,
                        FontAttributes = FontAttributes.Bold,
                        TextColor = Colors.Gray,
                        HorizontalTextAlignment = TextAlignment.Center,
                        LineBreakMode = LineBreakMode.TailTruncation
                    },
                    new Label
                    {
                        Text = Localized.DraftPage_ClipLock_LockedByOther(FormatLockOwner(otherLock)),
                        FontSize = 13,
                        TextColor = Colors.Gray,
                        HorizontalTextAlignment = TextAlignment.Center,
                        LineBreakMode = LineBreakMode.WordWrap
                    }
                }
            }
        };
    }

    private View CreateSlaveAcquireLockPlaceholder(ClipElementUI clip)
    {
        bool pending = _pendingLockOperations.Contains(clip.Id);
        var acquireButton = new Button
        {
            Text = pending ? Localized.DraftPage_ClipLock_Acquiring : Localized.DraftPage_ClipLock_AcquireButton,
            IsEnabled = !pending,
            HorizontalOptions = LayoutOptions.Center,
            Padding = new Thickness(20, 8)
        };
        acquireButton.Clicked += async (_, _) =>
        {
            acquireButton.IsEnabled = false;
            acquireButton.Text = Localized.DraftPage_ClipLock_Acquiring;
            try
            {
                await AcquireClipLockAsync(clip);
            }
            finally
            {
                if (!AlreadyDisappeared && !_pendingLockOperations.Contains(clip.Id))
                {
                    acquireButton.IsEnabled = true;
                    acquireButton.Text = Localized.DraftPage_ClipLock_AcquireButton;
                }
            }
        };

        return new ContentView
        {
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            Content = new VerticalStackLayout
            {
                Spacing = 12,
                Padding = new Thickness(20),
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label
                    {
                        Text = "\ue898",
                        FontFamily = "Icons",
                        FontSize = 36,
                        TextColor = Colors.Gray,
                        HorizontalOptions = LayoutOptions.Center
                    },
                    new Label
                    {
                        Text = clip.DisplayName,
                        FontSize = 15,
                        FontAttributes = FontAttributes.Bold,
                        HorizontalTextAlignment = TextAlignment.Center,
                        LineBreakMode = LineBreakMode.TailTruncation
                    },
                    new Label
                    {
                        Text = Localized.DraftPage_ClipLock_SlaveUnlockRequired,
                        FontSize = 13,
                        Opacity = 0.85,
                        HorizontalTextAlignment = TextAlignment.Center,
                        LineBreakMode = LineBreakMode.WordWrap
                    },
                    acquireButton
                }
            }
        };
    }

    internal async Task<bool> MoveClipToTrackAsync(ClipElementUI clip, int targetTrack)
    {
        if (!CanSessionEditClip(clip.Id))
        {
            ShowClipLockBlockedStatus(clip.Id);
            return false;
        }
        if (!Tracks.TryGetValue(targetTrack, out var targetLayout)) return false;
        int currentTrack = clip.origTrack ?? -1;
        if (currentTrack == targetTrack) return false;
        if (currentTrack >= 0 && (targetTrack >= SubTrackOffset) != (currentTrack >= SubTrackOffset)) return false;

        double clipWidth = FrameToPixel(GetClipFrameRange(clip).Duration);
        double currentX = FrameToPixel(GetClipFrameRange(clip).Start);
        double resolvedX = ResolveOverlapStartPixels(targetTrack, clip.Id, currentX, clipWidth, clip.SubLayerIndex);

        foreach (var track in Tracks.Values)
            track.Children.Remove(clip.Clip);

        clip.origTrack = targetTrack;
        clip.Clip.TranslationY = 0;
        clip.SetTimelineStart(EditPixelToFrame(resolvedX));
        clip.origX = clip.Clip.TranslationX;
        clip.layoutX = clip.Clip.TranslationX;
        clip.layoutY = 0;
        clip.defaultY = 0;
        targetLayout.Children.Add(clip.Clip);
        clip.ProjectTiming();

        string movedClipName = GetClipNameForChangeReason(clip, clip.Id.ToString());
        OnClipChanged?.Invoke(clip.Id, new ClipUpdateEventArgs
        {
            SourceId = clip.Id,
            SourceName = movedClipName,
            Reason = ClipUpdateReason.ClipItselfMove,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                ClipUpdateReason.ClipItselfMove,
                movedClipName,
                $"Moved to track {targetTrack}, x={Math.Round(clip.Clip.TranslationX, 2)}")
        });

        await UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
        SetStateOK();
        SetStatusText(Localized._Done);
        return true;
    }
}
