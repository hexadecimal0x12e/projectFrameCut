using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.DraftStuff;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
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
