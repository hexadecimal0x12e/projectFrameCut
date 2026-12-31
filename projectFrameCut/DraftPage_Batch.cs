using projectFrameCut.Editing;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Plugins;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Workspace.Modules;
using projectFrameCut.Asset;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.Sources;
using projectFrameCut.Render.Text;
using projectFrameCut.Render.VectorContent;
using projectFrameCut.Render.VectorContent.Components;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class DraftPage
{
    #region Batch lifecycle

    private sealed class GuiBatchState
    {
        public required Guid Id { get; init; }
        public required Guid Owner { get; init; }
        public required ProjectJSONStructure Project { get; set; }
        public required DraftStructureJSON Draft { get; init; }
        public required Dictionary<Guid, ClipDraftDTO> Clips { get; init; }
        public required Dictionary<string, AssetItem> Assets { get; init; }
        public required HashSet<int> Tracks { get; init; }
        public required HashSet<uint> MutedTracks { get; set; }
        public required Dictionary<string, string> PendingFiles { get; init; }
        public long StageRevision { get; init; }

        public ClipDraftDTO Read(Guid id) => Clips.GetValueOrDefault(id) ?? throw new KeyNotFoundException("Clip not found.");
        public ClipDraftDTO Edit(Guid id) => Read(id);
        public void Put(ClipDraftDTO clip) => Clips[clip.Id] = clip;
        public void Remove(Guid id) => Clips.Remove(id);
    }

    private GuiBatchState? _guiBatch;
    private Guid _lastGuiBatchId, _lastGuiBatchOwner;
    private object? _lastGuiBatchResult;
    private readonly SemaphoreSlim _guiEditGate = new(1, 1);
    private CancellationTokenSource? _guiBatchCancellation;
    private bool _guiBatchCancelPending;
    private readonly List<(Window Window, INavigation Navigation, GuiBatchPage Page, Microsoft.Maui.ITitleBar? TitleBar, string Title)> _guiBatchPages = [];
    private bool IsGuiBatchOverlayVisible => _guiBatchCancellation is not null || _guiBatchPages.Count > 0;

    private static T CloneGuiData<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, savingOpts), savingOpts)!;

    private async Task SetGuiBatchOverlayAsync(bool visible)
    {
        if (visible)
        {
            foreach (var window in MainMultiWindowView.StandaloneWindows.Select(w => w.Window).Prepend(Window).OfType<Window>().Distinct().ToArray())
            {
                if (ReferenceEquals(window, Window) && HasScriptTemplateOutput) continue;
                var navigation = ReferenceEquals(window, Window) ? Navigation : window.Page!.Navigation;
                var page = new GuiBatchPage(CancelGuiBatchFromUiAsync);
                Microsoft.Maui.ITitleBar? titleBar = null;
#if WINDOWS || MACCATALYST
                titleBar = window.TitleBar;
                window.TitleBar = null;
#endif
                _guiBatchPages.Add((window, navigation, page, titleBar, window.Title));
                await navigation.PushModalAsync(page, false);
            }
        }
        else
        {
            try
            {
                foreach (var (window, navigation, page, titleBar, title) in _guiBatchPages.ToArray().Reverse())
                {
                    page.DisableCancellation();
                    if (Application.Current?.Windows.Contains(window) == true)
                    {
                        if (navigation.ModalStack.Contains(page))
                        {
                            if (navigation.ModalStack.LastOrDefault() != page)
                                throw new InvalidOperationException("Close the active modal before leaving batch mode.");
                            await navigation.PopModalAsync(false);
                        }
#if WINDOWS || MACCATALYST
                        window.TitleBar = titleBar;
#endif
                        window.Title = title;
                    }
                    _guiBatchPages.RemoveAll(p => p.Page == page);
                }
                _guiBatchCancellation?.Dispose();
                _guiBatchCancellation = null;
            }
            catch (Exception ex)
            {
                foreach (var item in _guiBatchPages) item.Page.ShowError(ex);
                throw;
            }
        }
    }

    private async Task CancelGuiBatchFromUiAsync()
    {
        if (_guiBatchCancellation is not { } cts || _guiBatchCancelPending) return;
        _guiBatchCancelPending = true;
        foreach (var item in _guiBatchPages) item.Page.SetCancelling();
        try
        {
            Log("GUI RPC batch cancellation requested by the user.");
            cts.Cancel();
            CancelDynamicPreview();
            _renderOneFrameCts?.Cancel();
            await _guiEditGate.WaitAsync();
            try
            {
                if (ReferenceEquals(_guiBatchCancellation, cts)) await DiscardGuiBatchAsync();
            }
            finally { _guiEditGate.Release(); }
        }
        catch (Exception ex)
        {
            Log(ex, "Cancel GUI RPC batch", this);
            foreach (var item in _guiBatchPages) item.Page.ShowError(ex);
        }
        finally { _guiBatchCancelPending = false; }
    }

    private async Task DiscardGuiBatchAsync()
    {
        if (_guiBatch is { } batch)
        {
            var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            ProjectEditResponse result;
            using (BeginLocalEditingMutation())
            {
                result = await editing.CancelProjectEditBatchAsync(new() { Id = batch.Id, Owner = batch.Owner });
                InitializeEditingVersion(result.State.Version);
            }
            if (result.Saved) await PresentGuiBatchAsync(result, new() { DetailInfo = "RPC batch", NoSave = true }, CancellationToken.None);
            _lastGuiBatchId = batch.Id;
            _lastGuiBatchOwner = batch.Owner;
            _lastGuiBatchResult = result.Saved
                ? new { BatchId = batch.Id, result.OperationCount, CurrentSnapshotId = result.State.Version.SnapshotId } : null;
            Log($"GUI RPC batch {batch.Id} closed ({result.OperationCount} operations, saved={result.Saved}).");
            _guiBatch = null;
        }
        await SetGuiBatchOverlayAsync(false);
    }

    private GuiBatchState ReadGuiBatch(ProjectEditResponse result, Guid id, Guid owner)
    {
        var draft = JsonSerializer.Deserialize<DraftStructureJSON>(result.State.TimelineJson, savingOpts)!;
        return new()
        {
            Id = id, Owner = owner, Draft = draft, Project = JsonSerializer.Deserialize<ProjectJSONStructure>(result.State.ProjectJson, savingOpts)!,
            Clips = draft.Clips.ToDictionary(c => c.Id), MutedTracks = new(draft.MutedTracks ?? []),
            Assets = JsonSerializer.Deserialize<List<AssetItem>>(result.State.AssetsJson, savingOpts)!
                .Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!),
            Tracks = new(result.Tracks), PendingFiles = result.PendingFiles, StageRevision = result.StageRevision
        };
    }

    private async Task<object?> ExecuteGuiRequestAsync(GuiProjectRequest request, Guid connectionId, CancellationToken ct)
    {
        await _guiEditGate.WaitAsync(ct);
        bool wasGuiRpcRequest = _guiRpcRequest.Value;
        _guiRpcRequest.Value = true;
        try
        {
            var batchRequest = new ProjectEditBatchRequest { Id = request.BatchId, Owner = connectionId };
            var operation = request.Operation;
            if (operation == GuiProjectOperation.StartBatch)
            {
                if (IsReadonly || IsRemoteProject) throw new InvalidOperationException("Batch editing requires a writable local GUI project.");
                if (IsGuiBatchOverlayVisible) throw new InvalidOperationException("A project batch is already active.");
                var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
                _guiBatchCancellation = new();
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _guiBatchCancellation.Token);
                try
                {
                    await SetGuiBatchOverlayAsync(true);
                    batchCts.Token.ThrowIfCancellationRequested();
                    if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
                    CancelDynamicPreview();
                    DynamicPreviewProvider.CancelClipWarmups();
                    _renderOneFrameCts?.Cancel();
                    foreach (var cts in _perClipThumbCts.Values) cts.Cancel();
                    CancelGeneratedSoundTrackSync();
                    await saveLocker.WaitAsync(batchCts.Token);
                    saveLocker.Release();
                    var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, wrapSoundtrackAsClip: true, rebuildEffects: false);
                    batchRequest.Draft = CaptureEditingDraft(draft, null, noSave: true);
                    batchRequest.Tracks = Tracks.Keys.ToList();
                    // Allow a dispatched start to return its batch ID even if the caller is cancelling.
                    batchCts.Token.ThrowIfCancellationRequested();
                    ProjectEditResponse started;
                    using (BeginLocalEditingMutation())
                    {
                        started = await editing.StartProjectEditBatchAsync(batchRequest);
                        InitializeEditingVersion(started.State.Version);
                    }
                    _guiBatch = ReadGuiBatch(started, request.BatchId, connectionId);
                    if (batchCts.IsCancellationRequested)
                    {
                        await DiscardGuiBatchAsync();
                        batchCts.Token.ThrowIfCancellationRequested();
                    }
                    Log($"GUI RPC batch {request.BatchId} started.");
                    return new { BatchId = request.BatchId, OperationCount = 0 };
                }
                catch
                {
                    if (_guiBatch is not null) await DiscardGuiBatchAsync();
                    else await SetGuiBatchOverlayAsync(false);
                    throw;
                }
            }
            if (_guiBatch is not { } batch)
            {
                if (request.BatchId != Guid.Empty && request.BatchId == _lastGuiBatchId && connectionId == _lastGuiBatchOwner)
                {
                    if (operation == GuiProjectOperation.CompleteBatch && _lastGuiBatchResult is not null) return _lastGuiBatchResult;
                    if (operation == GuiProjectOperation.StopBatch && _lastGuiBatchResult is null)
                        return new { BatchId = request.BatchId, Cancelled = true, Saved = false };
                }
                if (request.BatchId != Guid.Empty || operation is GuiProjectOperation.CompleteBatch or GuiProjectOperation.StopBatch)
                    throw new InvalidOperationException("No matching project batch is active.");
                return await ExecuteGuiProjectAsync(request, ct);
            }
            if (operation is GuiProjectOperation.ExportFrameSequence or GuiProjectOperation.ExportAudioSamples
                or GuiProjectOperation.GetFramePreview or GuiProjectOperation.GetClipFramePreview or GuiProjectOperation.GetClipTransformPreview)
                throw new InvalidOperationException("Complete or cancel the batch before requesting a preview.");
            if (connectionId != batch.Owner)
            {
                if (!operation.ToString().StartsWith("Get", StringComparison.Ordinal))
                    throw new InvalidOperationException("Another RPC connection owns the active project batch.");
                return await ExecuteGuiProjectAsync(request, ct);
            }
            if (request.BatchId != batch.Id) throw new InvalidOperationException("The request does not identify the active project batch.");
            if (operation == GuiProjectOperation.StopBatch)
            {
                await DiscardGuiBatchAsync();
                return new { BatchId = batch.Id, Cancelled = _lastGuiBatchResult is null, Saved = _lastGuiBatchResult is not null };
            }
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _guiBatchCancellation!.Token);
            ct = requestCts.Token;
            ct.ThrowIfCancellationRequested();
            var client = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            if (operation == GuiProjectOperation.CompleteBatch)
            {
                using var parameters = JsonDocument.Parse(request.ParametersJson);
                batchRequest.AsClipGroup = new GuiEditArgs(parameters.RootElement).Bool("AsClipGroup");
                var change = CreateGuiProjectChange(request);
                batchRequest.Change = CaptureEditingChange(change);
                ProjectEditResponse completed;
                using (BeginLocalEditingMutation())
                {
                    completed = await client.CompleteProjectEditBatchAsync(batchRequest, ct);
                    InitializeEditingVersion(completed.State.Version);
                }
                foreach (var item in _guiBatchPages) item.Page.DisableCancellation();
                if (completed.Saved) await PresentGuiBatchAsync(completed, change, ct);
                _lastGuiBatchId = batch.Id;
                _lastGuiBatchOwner = batch.Owner;
                _lastGuiBatchResult = new { BatchId = batch.Id, completed.OperationCount, CurrentSnapshotId = completed.State.Version.SnapshotId };
                _guiBatch = null;
                await SetGuiBatchOverlayAsync(false);
                Log($"GUI RPC batch {batch.Id} committed ({completed.OperationCount} operations).");
                return _lastGuiBatchResult;
            }
            if (operation is GuiProjectOperation.Save or GuiProjectOperation.UndoProjectHistory or GuiProjectOperation.RedoProjectHistory
                or GuiProjectOperation.RestoreProjectHistory or GuiProjectOperation.SaveClipEffectGroup
                or GuiProjectOperation.AddExternalSource or GuiProjectOperation.SetExternalSource or GuiProjectOperation.RemoveExternalSource)
                throw new InvalidOperationException("Complete or cancel the batch before running this operation.");

            var editKind = operation switch
            {
                GuiProjectOperation.AddAsset => ProjectEditKind.ImportProjectAsset,
                GuiProjectOperation.RemoveAsset => ProjectEditKind.RemoveProjectAsset,
                _ => GetProjectEditKind(operation)
            };
            if (editKind is { } kind)
            {
                var updated = await client.ExecuteProjectEditAsync(new()
                {
                    Kind = kind, ParametersJson = request.ParametersJson, BatchId = batch.Id, Owner = batch.Owner
                }, ct);
                _guiBatch = batch = ReadGuiBatch(updated, batch.Id, batch.Owner);
                return GetGuiProjectEditResult(kind, updated, id => GuiClipSnapshot(batch.Read(id)));
            }

            _guiBatch = batch = ReadGuiBatch(await client.ReadProjectEditBatchAsync(batchRequest, ct), batch.Id, batch.Owner);
            var result = await ExecuteGuiBatchDataAsync(request, batch, ct);
            ct.ThrowIfCancellationRequested();
            if (!operation.ToString().StartsWith("Get", StringComparison.Ordinal))
            {
                batch.Draft.Clips = batch.Clips.Values.ToArray();
                batch.Draft.MutedTracks = batch.MutedTracks;
                batchRequest.Draft = new()
                {
                    ProjectJson = JsonSerializer.Serialize(batch.Project, savingOpts),
                    TimelineJson = JsonSerializer.Serialize(batch.Draft, savingOpts),
                    AssetsJson = JsonSerializer.Serialize(batch.Assets.Values.ToList(), savingOpts)
                };
                batchRequest.PendingFiles = batch.PendingFiles;
                batchRequest.Tracks = batch.Tracks.ToList();
                batchRequest.StageRevision = batch.StageRevision;
                _guiBatch = ReadGuiBatch(await client.StageProjectEditBatchAsync(batchRequest, ct), batch.Id, batch.Owner);
            }
            return result;
        }
        finally
        {
            _guiRpcRequest.Value = wasGuiRpcRequest;
            _guiEditGate.Release();
        }
    }

    private async Task PresentGuiBatchAsync(ProjectEditResponse result, ClipUpdateEventArgs change, CancellationToken ct)
    {
        change.DetailInfo = "RPC batch";
        change.NoSave = true;
        await ApplyProjectEditResultAsync(result, change, ct);
    }

    private static ProjectEditKind? GetProjectEditKind(GuiProjectOperation operation) => operation switch
    {
        GuiProjectOperation.SetClip => ProjectEditKind.PatchClip,
        GuiProjectOperation.RemoveClip => ProjectEditKind.RemoveClip,
        GuiProjectOperation.SplitClip => ProjectEditKind.SplitClip,
        GuiProjectOperation.JoinClip => ProjectEditKind.JoinClips,
        GuiProjectOperation.SplitClipGroup => ProjectEditKind.UngroupClips,
        GuiProjectOperation.RemoveTrack => ProjectEditKind.RemoveTrack,
        GuiProjectOperation.SetSettings => ProjectEditKind.SetSettings,
        _ => null
    };

    private static object? GetGuiProjectEditResult(ProjectEditKind kind, ProjectEditResponse result, Func<Guid, object> snapshot)
        => kind switch
        {
            ProjectEditKind.SplitClip or ProjectEditKind.UngroupClips =>
                JsonSerializer.Deserialize<Guid[]>(result.ResultJson)!.Select(snapshot).ToArray(),
            ProjectEditKind.PatchClip or ProjectEditKind.JoinClips => snapshot(JsonSerializer.Deserialize<Guid>(result.ResultJson)),
            ProjectEditKind.RemoveClip => null,
            _ => JsonSerializer.Deserialize<JsonElement>(result.ResultJson)
        };

    private async Task<ProjectEditResponse> ExecutePageEditAsync(ProjectEditKind kind, string parameters,
        ClipUpdateEventArgs change, CancellationToken ct = default, bool refreshContent = true, Guid uploadId = default)
    {
        var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
        var editingVersion = GetEditingVersion();
        ProjectEditResponse result;
        using (BeginLocalEditingMutation())
        {
            result = await editing.ExecuteProjectEditAsync(new()
            {
                Kind = kind, ParametersJson = parameters, Tracks = Tracks.Keys.ToList(),
                Change = CaptureEditingChange(change),
                SessionId = editingVersion?.SessionId ?? Guid.Empty, UploadId = uploadId,
                ExpectedRevision = kind is ProjectEditKind.SetSettings or ProjectEditKind.RelinkAsset ? editingVersion?.Revision ?? 0 : 0,
                OnBehalfOfSessionId = ActingEditingSessionId
            }, ct);
            InitializeEditingVersion(result.State.Version, change.ToString());
        }
        await ApplyProjectEditResultAsync(result, change, ct, refreshContent);
        ScheduleHistoryRefreshAfterEdit(editing, result.State.Version);
        return result;
    }

    private async Task<ProjectEditResponse> ExecuteUserEditAsync(ProjectEditKind kind, object parameters,
        ClipUpdateEventArgs change, bool refreshContent = true, Guid uploadId = default, CancellationToken ct = default)
    {
        await _guiEditGate.WaitAsync(ct);
        try { return await ExecutePageEditAsync(kind, JsonSerializer.Serialize(parameters, savingOpts), change, ct, refreshContent, uploadId); }
        finally { _guiEditGate.Release(); }
    }

    internal Task ApplyProjectSettingsAsync(JsonElement patch, Guid uploadId = default, CancellationToken ct = default)
        => ExecuteUserEditAsync(ProjectEditKind.SetSettings, patch, new() { Reason = ClipUpdateReason.PropertyChanged },
            refreshContent: false, uploadId: uploadId, ct: ct);

    private async Task SelectAfterUngroupAsync(string clipIdsJson)
    {
        ClearSelectionInternal();
        foreach (var id in JsonSerializer.Deserialize<Guid[]>(clipIdsJson) ?? [])
            if (Clips.TryGetValue(id, out var clip)) AddClipToSelection(clip);
        await RefreshSelectionUiAsync();
    }

    private async Task ApplyProjectEditResultAsync(ProjectEditResponse result, ClipUpdateEventArgs change, CancellationToken ct,
        bool refreshContent = true)
    {
        var state = result.State;
        var draft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
        var project = JsonSerializer.Deserialize<ProjectJSONStructure>(state.ProjectJson, savingOpts)!;
        var assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;
        InitializeEditingVersion(state.Version, change.ToString());
        ProjectInfo.LastChanged = project.LastChanged;
        ProjectInfo.NormallyExited = project.NormallyExited;
        ProjectInfo.PluginUsed = project.PluginUsed;
        ProjectInfo.Properties = new(project.Properties);
        ProjectInfo.UserDefinedProperties = new(project.UserDefinedProperties);
        bool frameRateChanged = project.TargetFrameRate != ProjectInfo.TargetFrameRate;
        if (frameRateChanged) SecondsPerFrame = 1d / Math.Max(1, project.TargetFrameRate);
        if (refreshContent || frameRateChanged)
            await ApplyGuiBatchDataToUiAsync(draft, project, assets.Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!),
                new(result.Tracks));
        else
        {
            ProjectSettingsSnapshot.Capture(project).ApplyTo(ProjectInfo);
            RestoreMutedTracks(draft);
            previewer.ProjectJson = state.ProjectJson;
            RefreshAnnotationMarkers();
        }
        _workspace.GetModule<TimelineModule>().ResetDraft(draft);
        _workspace.GetModule<ProjectModule>().MarkDirty(change.ToString());
        await DraftChangedAsync(this, change, throwOnFailure: true, cancellationToken: ct, committedDraft: draft);
        RefreshHistorySubWindowContent();
        _activeHistoryProvider?.NotifyExternalSnapshotChanged();
    }

    private async Task ApplyGuiBatchDataToUiAsync(DraftStructureJSON draft, ProjectJSONStructure project,
        Dictionary<string, AssetItem> assets, HashSet<int> tracks)
    {
        var imported = DraftImportAndExportHelper.ImportFromJSON(draft, project);
        ProjectSettingsSnapshot.Capture(project).ApplyTo(ProjectInfo);
        ProjectInfo.Properties = new(project.Properties);
        ProjectInfo.UserDefinedProperties = new(project.UserDefinedProperties);
        foreach (var track in Tracks.Values) track.Children.Clear();
        Clips = new ConcurrentDictionary<Guid, ClipElementUI>(imported.Item1);
        Assets = new ConcurrentDictionary<string, AssetItem>(assets);
        ClipEditor.SetAssets(Assets);
        _workspace.GetModule<AssetModule>().Reset(Assets.Values);
        var effectiveTracks = new HashSet<int>(tracks);
        foreach (var annotation in ProjectAnnotations.ReadJson(ProjectInfo.Properties.GetValueOrDefault(ProjectAnnotations.PropertyKey)))
            effectiveTracks.Add(annotation.TrackId);
        if (effectiveTracks.Count == 0 && Tracks.ContainsKey(0))
            effectiveTracks.Add(0);
        foreach (int track in Tracks.Keys.Except(effectiveTracks).ToArray()) RemoveEmptyGuiBatchTrack(track);
        foreach (int track in effectiveTracks.Order()) if (!Tracks.ContainsKey(track)) AddATrack(track);
        foreach (var clip in Clips.Values.OrderBy(c => c.origTrack).ThenBy(c => c.origX))
        {
            RegisterClip(clip, false);
            AddAClip(clip, false);
        }
        RestoreMutedTracks(draft);
        NormalizeLoadedClipFrameSemantics();
        await UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
        previewer.ProjectJson = JsonSerializer.Serialize(ProjectInfo, savingOpts);
        await RefreshRestoredSelectionAsync(refreshPreview: false);
    }

    private async Task CloseGuiBatchAsync()
    {
        _guiBatchCancellation?.Cancel();
        await _guiEditGate.WaitAsync();
        try { await DiscardGuiBatchAsync(); }
        finally { _guiEditGate.Release(); }
    }

    private void RemoveEmptyGuiBatchTrack(int id)
    {
        var heads = id >= SubTrackOffset ? SubTrackHeadLayout : TrackHeadLayout;
        var contents = id >= SubTrackOffset ? SubTrackContentLayout : TrackContentLayout;
        var head = heads.Children.OfType<Border>().FirstOrDefault(b => GetTrackIdFromHeaderBorder(b) == id);
        var content = contents.Children.OfType<Border>().FirstOrDefault(b => b.BindingContext is int track && track == id);
        if (head is not null) heads.Children.Remove(head);
        if (content is not null) contents.Children.Remove(content);
        Tracks.TryRemove(id, out _);
    }

    #endregion

    #region Data editing

    private static object GuiClipSnapshot(ClipDraftDTO dto) => new
    {
        ClipId = dto.Id, dto.Name, Type = dto.ClipType.ToString(), TrackId = dto.LayerIndex, dto.StartFrame,
        DurationFrames = dto.Duration, SourceStartFrame = dto.RelativeStartFrame, dto.FilePath,
        WidthPixels = dto.TargetWidth, HeightPixels = dto.TargetHeight, XPixels = dto.TargetX, YPixels = dto.TargetY,
    };

    private IEnumerable<ClipDraftDTO> GetGuiVectorDtos(GuiBatchState? batch) => batch is null
        ? Clips.Values.Where(IsGuiVectorClip).Select(GuiEditableDto) : batch.Clips.Values;

    private ClipDraftDTO SaveGuiVectorClip(ClipDraftDTO dto, List<IVectorComponent> components, CancellationToken ct, GuiBatchState? batch)
    {
        ct.ThrowIfCancellationRequested();
        if (batch is null) return GuiEditableDto(ReplaceGuiVectorClip(dto, components, ct));
        batch.Put(dto);
        return dto;
    }

    private static ClipDraftDTO NewGuiBatchClip(GuiBatchState batch, GuiEditArgs a, ClipMode type, string name)
    {
        var dto = new ClipDraftDTO
        {
            Id = Guid.NewGuid(), Name = a.String("Name", name)!, ClipType = type,
            TypeName = type == ClipMode.AudioClip ? nameof(SoundTrackToClipWrapper) : type.ToString(),
            FromPlugin = InternalPluginBase.InternalPluginBaseID, LayerIndex = a.UInt("TrackId"), SubLayerIndex = a.UInt("TrackId"),
            StartFrame = a.UInt("StartFrame"), Duration = a.UInt("DurationFrames", 300), RelativeStartFrame = a.UInt("SourceStartFrame"),
            FrameTime = 1f / batch.Project.TargetFrameRate, SecondPerFrameRatio = 1,
            IsInfiniteLength = true, TargetWidth = a.Int("WidthPixels", batch.Project.RelativeWidth),
            TargetHeight = a.Int("HeightPixels", batch.Project.RelativeHeight),
            MetaData = new()
            {
                [ClipDraftDTO.ProjectFrameRateMetaKey] = batch.Project.TargetFrameRate,
                [ClipDraftDTO.FrameSemanticVersionMetaKey] = ClipDraftDTO.CurrentFrameSemanticVersion,
            },
        };
        return ApplyGuiBatchParameters(batch, dto, a.Json);
    }

    private static ClipDraftDTO ApplyGuiBatchParameters(GuiBatchState batch, ClipDraftDTO dto, JsonElement parameters)
    {
        dto = TimelineEditing.Patch(dto, parameters, batch.Tracks);
        if ((ulong)dto.StartFrame + dto.Duration > int.MaxValue || dto.RelativeStartFrame > int.MaxValue)
            throw new ArgumentException("Clip exceeds the timeline range.");
        return dto;
    }

    private async Task<object?> ExecuteGuiBatchDataAsync(GuiProjectRequest request, GuiBatchState batch, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(request.ParametersJson);
        var a = new GuiEditArgs(document.RootElement);
        var operation = request.Operation;
        ct.ThrowIfCancellationRequested();
        switch (operation)
        {
            case GuiProjectOperation.GetInfo:
                return new
                {
                    SessionId = _guiSessionId, Name = batch.Project.ProjectName, WidthPixels = batch.Project.RelativeWidth,
                    HeightPixels = batch.Project.RelativeHeight, FrameRate = batch.Project.TargetFrameRate,
                    DurationFrames = batch.Clips.Values.Select(c => checked(c.StartFrame + GuiBatchDuration(c, batch.Project.TargetFrameRate))).DefaultIfEmpty().Max(),
                    ClipCount = batch.Clips.Count, TrackCount = batch.Tracks.Count, AssetCount = batch.Assets.Count,
                    WorkingPath, CurrentFrame, CurrentSnapshotId = CurrentSnapshotID, BatchId = batch.Id,
                };
            case GuiProjectOperation.GetClip:
                return batch.Clips.Values.Where(c => (!a.Has("ClipId") || c.Id == a.Guid("ClipId"))
                    && (!a.Has("TrackId") || c.LayerIndex == a.UInt("TrackId"))
                    && (!a.Has("Name") || c.Name.Contains(a.String("Name")!, StringComparison.OrdinalIgnoreCase))).Select(GuiClipSnapshot).ToArray();
            case GuiProjectOperation.AddClip:
                {
                    if (a.Has("FilePath") && a.Has("AssetId")) throw new ArgumentException("Choose FilePath or AssetId.");
                    var asset = a.Has("AssetId") ? batch.Assets.GetValueOrDefault(a.String("AssetId")!)
                        ?? throw new KeyNotFoundException("Asset not found.") : a.Has("FilePath") ? ProbeGuiBatchAsset(a.String("FilePath")!, a.String("Name")) : null;
                    if (asset?.RemoteSource is { } reference)
                    {
                        var path = await RemoteAssetSources.ResolveAsync(reference, ct);
                        if (asset.Path != path)
                        {
                            asset = asset with { Path = path, ThumbnailPath = null, SourceHash = null };
                            projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance.ProbeAsset(asset);
                            asset.SourceHash = await HashServices.ComputeFileHashAsync(path, null, ct);
                            batch.Assets[asset.AssetId!] = asset;
                        }
                    }
                    if (asset?.AssetType == AssetType.Subtitle && a.Has("AssetId"))
                    {
                        var parameters = JsonNode.Parse(a.Json.GetRawText())!.AsObject();
                        parameters.Remove("AssetId");
                        parameters["FilePath"] = batch.PendingFiles.GetValueOrDefault(asset.Path!, asset.Path!);
                        return ExecuteGuiBatchSubtitle(GuiProjectOperation.AddSubtitleClip,
                            new GuiEditArgs(JsonSerializer.SerializeToElement(parameters)), batch);
                    }
                    if (asset?.AssetType == AssetType.VectorComposition)
                    {
                        var component = VectorClipServices.Import(batch.PendingFiles.GetValueOrDefault(asset.Path!, asset.Path!));
                        var dto = NewGuiBatchClip(batch, a, ClipMode.VectorComponentClip, asset.Name);
                        dto.IsInfiniteLength = false;
                        dto.SourceDuration = dto.Duration;
                        VectorClipServices.SetDefinition(batch.Project, dto, [component], true);
                        batch.Put(dto);
                        return GuiClipSnapshot(dto);
                    }
                    var clip = NewGuiBatchClip(batch, a, asset?.GetClipMode() ?? ClipMode.Special, asset?.Name ?? "New Clip");
                    if (asset is not null)
                    {
                        clip.FilePath = a.Has("AssetId") ? "$" + asset.AssetId : asset.Path;
                        clip.IsInfiniteLength = asset.isInfiniteLength;
                        clip.SourceDuration = asset.ClipType == ClipMode.VideoClip && !asset.isInfiniteLength
                            ? asset.GetLengthInFrames(batch.Project.TargetFrameRate)
                            : asset.Duration;
                        clip.FrameTime = asset.SecondPerFrame > 0 ? asset.SecondPerFrame : clip.FrameTime;
                        if (a.Has("AssetId") && !a.Has("DurationFrames")) clip.Duration = asset.isInfiniteLength
                            ? SettingsManager.GetSettingAs<uint>("Edit_DefaultInfLengthClipLength", 300, 300)
                            : Math.Max(1u, asset.GetLengthInFrames(batch.Project.TargetFrameRate));
                        if ((ulong)clip.StartFrame + clip.Duration > int.MaxValue) throw new ArgumentException("Clip exceeds the timeline range.");
                        if (!a.Has("WidthPixels") && asset.Width > 0) clip.TargetWidth = asset.Width;
                        if (!a.Has("HeightPixels") && asset.Height > 0) clip.TargetHeight = asset.Height;
                    }
                    batch.Put(clip);
                    SyncGuiBatchAudio(batch, clip);
                    return GuiClipSnapshot(clip);
                }
            case GuiProjectOperation.CopyClip:
                {
                    var clip = CloneGuiData(batch.Read(a.Guid("ClipId")));
                    clip.Id = Guid.NewGuid();
                    clip.Name = a.String("Name", "Copy of " + clip.Name)!;
                    clip.BindedSoundTrack = "";
                    clip.StartFrame = a.UInt("StartFrame", checked(clip.StartFrame + clip.Duration));
                    clip.LayerIndex = a.UInt("TrackId", clip.LayerIndex);
                    clip.EffectProviders = TransformProcessing.CopySingleInputs(clip.EffectProviders);
                    clip.MetaData?.Remove(SoundTrackMetadata.ProbeSourceKey);
                    clip.MetaData?.Remove(SoundTrackMetadata.ProbeHasStreamKey);
                    clip = ApplyGuiBatchParameters(batch, clip, a.Json);
                    batch.Put(clip);
                    SyncGuiBatchAudio(batch, clip);
                    return GuiClipSnapshot(clip);
                }
            case GuiProjectOperation.GetTrack:
                return batch.Tracks.Order().Where(t => !a.Has("TrackId") || t == a.Int("TrackId"))
                    .Select(t => new { TrackId = t, ClipCount = batch.Clips.Values.Count(c => c.LayerIndex == t) }).ToArray();
            case GuiProjectOperation.AddTrack:
            case GuiProjectOperation.AddSubTrack:
                {
                    bool sub = operation == GuiProjectOperation.AddSubTrack;
                    int id = a.Int("TrackId", batch.Tracks.Where(t => (t >= SubTrackOffset) == sub).DefaultIfEmpty(sub ? SubTrackOffset - 1 : -1).Max() + 1);
                    if (id < 0 || (id >= SubTrackOffset) != sub || batch.Tracks.Contains(id)) throw new ArgumentException("Invalid or duplicate track ID.");
                    for (int i = sub ? SubTrackOffset : 0; i <= id; i++) batch.Tracks.Add(i);
                    return new { TrackId = id };
                }
            case GuiProjectOperation.GetAsset:
                return batch.Assets.Values.Where(v => (!a.Has("AssetId") || v.AssetId == a.String("AssetId"))
                    && (!a.Has("Name") || v.Name.Contains(a.String("Name")!, StringComparison.OrdinalIgnoreCase)))
                    .Select(v => new { v.AssetId, v.Name, v.Path, Type = v.AssetType.ToString(), v.Width, v.Height, v.Duration }).ToArray();
            case GuiProjectOperation.AddTextClip:
            case GuiProjectOperation.SetTextClipStyle:
                {
                    var clip = operation == GuiProjectOperation.AddTextClip ? NewGuiBatchClip(batch, a, ClipMode.TextClip, a.String("Text", "Text")!) : batch.Edit(a.Guid("ClipId"));
                    if (clip.ClipType != ClipMode.TextClip) throw new ArgumentException("Clip is not a text clip.");
                    var style = operation == GuiProjectOperation.AddTextClip ? TimelineEditingService.ResolveTextStyleProvider(a.String("StyleId") ?? "")
                        : TextClipStyles.Restore(clip.MetaData!);
                    if (style is null) throw new KeyNotFoundException("Text style not found.");
                    if (operation == GuiProjectOperation.AddTextClip) style.BasicText = a.String("Text", "")!;
                    TimelineEditingService.ApplyTextStyleFields(style, a.Fields(), strict: true);
                    clip.MetaData ??= new();
                    clip.MetaData["TextEntries"] = TimelineEditingService.BuildTextEntriesWithFontFallback(style).ToList();
                    TextClipStyles.Save(style, clip.MetaData);
                    SyncGuiBatchTextArguments(clip, style);
                    batch.Put(clip);
                    return GuiClipSnapshot(clip);
                }
            case GuiProjectOperation.GetVectorClip: case GuiProjectOperation.AddVectorCanvasClip: case GuiProjectOperation.AddVectorComponentClip:
            case GuiProjectOperation.SetVectorClip: case GuiProjectOperation.GetVectorComponent: case GuiProjectOperation.AddVectorComponent:
            case GuiProjectOperation.SetVectorComponent: case GuiProjectOperation.RemoveVectorComponent:
                return ExecuteGuiVectorOperation(operation, a.Json, ct, batch);
            case GuiProjectOperation.GetSubtitleClip: case GuiProjectOperation.AddSubtitleClip: case GuiProjectOperation.SetSubtitleClip:
            case GuiProjectOperation.GetSubtitleCue: case GuiProjectOperation.AddSubtitleCue: case GuiProjectOperation.SetSubtitleCue: case GuiProjectOperation.RemoveSubtitleCue:
                return ExecuteGuiBatchSubtitle(operation, a, batch);
            case GuiProjectOperation.GetSettings: return ProjectSettingsEditing.Describe(batch.Project);
            case GuiProjectOperation.GetClipProperties: case GuiProjectOperation.SetClipProperties:
            case GuiProjectOperation.GetClipGeometry: case GuiProjectOperation.SetClipGeometry:
                return ExecuteGuiBatchProperties(operation, a, batch);
            case GuiProjectOperation.AddSolidColorClip: case GuiProjectOperation.AddEmptyVideoClip: case GuiProjectOperation.AddMaskClip:
                return AddGuiBatchSourceClip(operation, a, batch);
            case GuiProjectOperation.AddExternalSourceClip:
                return await AddGuiExternalSourceClipAsync(a, ct, batch);
            case GuiProjectOperation.GetClipEffectProvider:
                return CopyGuiEffectProviders(new GuiEffectClip(batch.Read(a.Guid("ClipId")))).Values
                    .Where(p => (!a.Has("ProviderId") || p.Id == a.Guid("ProviderId")) && (!a.Has("TypeName") || p.TypeName == a.String("TypeName")))
                    .Select(p => GuiProvider(p, a.Guid("ClipId"))).ToArray();
            case GuiProjectOperation.GetClipTransform: case GuiProjectOperation.SetClipTransform: case GuiProjectOperation.RemoveClipTransform:
                return ExecuteGuiBatchTransform(operation, a, batch);
            case GuiProjectOperation.GetEffectProviderType: case GuiProjectOperation.GetEffectProviderField:
            case GuiProjectOperation.GetTextStyle: case GuiProjectOperation.GetTextStyleField: case GuiProjectOperation.GetVectorComponentType:
            case GuiProjectOperation.GetMaskSourceType: case GuiProjectOperation.GetTransformType: case GuiProjectOperation.GetEffectGroupTemplate:
            case GuiProjectOperation.GetProjectHistory: case GuiProjectOperation.GetExternalSource:
                return await ExecuteGuiProjectAsync(request, ct);
            default:
                return await ExecuteGuiEffectOperationAsync(operation, a.Json, ct, batchClip: new GuiEffectClip(batch.Edit(a.Guid("ClipId"))));
        }
    }

    private static AssetItem ProbeGuiBatchAsset(string path, string? name)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Source file not found.", path);
        var asset = new AssetItem { AssetId = Guid.NewGuid().ToString(), Name = name ?? Path.GetFileNameWithoutExtension(path), Path = path,
            AssetType = AssetItem.GetAssetType(path), CreatedAt = DateTime.Now, IsReference = true };
        asset.ClipType = asset.GetClipMode();
        projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance.ProbeAsset(asset);
        return asset;
    }

    #endregion

    #region Effect providers

    // The effect editor only needs clip data; live controls are optional.
    private sealed class GuiEffectClip
    {
        public ClipElementUI? Live { get; }
        public ClipDraftDTO Dto { get; }
        public Guid Id => Dto.Id;
        public ClipMode ClipType => Dto.ClipType;
        public Dictionary<string, object> ExtraData => Dto.MetaData ??= new();
        public IReadOnlyList<EffectStage> SupportedStages { get; set; }
        public Dictionary<Guid, IEffectProvider>? EffectProviders { get; set; }
        public int TargetX => Live?.TargetX ?? Dto.TargetX;
        public int TargetY => Live?.TargetY ?? Dto.TargetY;
        public int TargetWidth => Live?.TargetWidth ?? Dto.TargetWidth;
        public int TargetHeight => Live?.TargetHeight ?? Dto.TargetHeight;
        public float Rotation => Live?.Rotation ?? Dto.Rotation;
        public float Opacity => Live?.Opacity ?? Dto.Opacity;

        public GuiEffectClip(DraftPage page, ClipElementUI clip)
        {
            Live = clip;
            Dto = DraftImportAndExportHelper.ExportClipElementFromDraftPage(page, clip, rebuildEffects: false);
            Dto.MetaData = clip.ExtraData;
            EffectProviders = clip.EffectProviders;
            SupportedStages = clip.SupportedStages;
        }

        public GuiEffectClip(ClipDraftDTO dto)
        {
            Dto = dto;
            EffectProviders = EffectBindingHelper.MigrateToEffectProviders(CloneGuiData(dto.EffectProviders), null);
            if (EffectProviders.Count != (dto.EffectProviders?.Length ?? 0)) throw new InvalidOperationException("A clip effect provider is unavailable.");
            SupportedStages = dto.ClipType == ClipMode.AudioClip ? EffectStages.Audio
                : dto.ClipType == ClipMode.MarkingClip && RenderOutputClip.IsRenderOutput(dto) ? [EffectStage.Composition]
                : dto.ClipType is ClipMode.TextClip or ClipMode.SubtitleClip ? EffectStages.Text
                : dto.ClipType is ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip ? EffectStages.Vector
                : dto.TypeName == nameof(projectFrameCut.Render.ClipsAndTracks.VectorPhotoClip) || string.Equals(Path.GetExtension(dto.FilePath), ".svg", StringComparison.OrdinalIgnoreCase)
                    ? EffectStages.VectorImage : EffectStages.Picture;
        }

        public EffectTarget GetEffectSelectionTarget(EffectStage stage) => Live?.GetEffectSelectionTarget(stage) ?? (stage switch
        {
            EffectStage.Text => EffectTarget.Text | EffectTarget.ValueProvider,
            EffectStage.VectorContent => EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ValueProvider,
            EffectStage.SpeedVariance => EffectTarget.SpeedVariance | EffectTarget.ValueProvider,
            EffectStage.Composition => EffectTarget.Transform | EffectTarget.ValueProvider
                | (ClipType == ClipMode.AudioClip ? EffectTarget.Audio | EffectTarget.AudioMixture
                    : EffectTarget.Mixture | EffectTarget.Video | EffectTarget.ColorAdjustment
                        | (ClipType == ClipMode.VideoClip || !string.IsNullOrWhiteSpace(Dto.BindedSoundTrack) ? EffectTarget.Audio | EffectTarget.AudioMixture : 0)),
            EffectStage.SourceReplacement => EffectTarget.SourceReplacement | EffectTarget.ValueProvider,
            EffectStage.Render => EffectTarget.ValueProvider | (ClipType == ClipMode.AudioClip ? EffectTarget.Audio
                : EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | (!string.IsNullOrWhiteSpace(Dto.BindedSoundTrack) ? EffectTarget.Audio : 0)),
            _ => EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | EffectTarget.ValueProvider,
        });

        public EffectTarget GetEffectTarget() => Live?.GetEffectTarget() ?? (ClipType switch
        {
            ClipMode.Special or ClipMode.MarkingClip => EffectTarget.NotSpecified,
            ClipMode.AudioClip => EffectTarget.Audio,
            ClipMode.TextClip or ClipMode.SubtitleClip => EffectTarget.Text | EffectTarget.Video | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
            ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip => EffectTarget.Video | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
            _ => EffectTarget.Video | EffectTarget.ClipPosition | (SupportedStages.Contains(EffectStage.VectorContent) ? EffectTarget.VectorPicture : 0),
        });
    }

    private GuiEffectClip? FindGuiEffectClip(Guid id, bool batch)
        => batch ? _guiBatch!.Clips.TryGetValue(id, out var dto) ? new(dto) : null
            : Clips.TryGetValue(id, out var clip) ? new(this, clip) : null;

    private IEnumerable<GuiEffectClip> GetGuiEffectClips(bool batch)
        => batch ? _guiBatch!.Clips.Values.Select(c => new GuiEffectClip(c))
            : Clips.Values.Where(c => !c.IsGhost && !c.IsShadow).Select(c => new GuiEffectClip(this, c));

    private ClipArgumentProvider CreateGuiClipArguments(ClipElementUI clip, Guid id) => CreateGuiClipArguments(new GuiEffectClip(this, clip), id);
    private Dictionary<Guid, IEffectProvider> CopyGuiEffectProviders(ClipElementUI clip) => CopyGuiEffectProviders(new GuiEffectClip(this, clip));

    private static void SaveGuiBatchClipArguments(ClipDraftDTO clip, Dictionary<Guid, IEffectProvider> providers)
    {
        if (providers.Values.OfType<ClipArgumentProvider>().SingleOrDefault() is { } arguments)
            clip.MetaData = ClipInfoBuilder.ApplyClipArgumentEdits(clip, arguments);
    }

    private static void SyncGuiBatchTextArguments(ClipDraftDTO clip, ITextClipStyleProvider style)
    {
        var providers = EffectBindingHelper.MigrateToEffectProviders(clip.EffectProviders, null);
        foreach (var arguments in providers.Values.OfType<ClipArgumentProvider>())
        {
            bool Valid(string key) => !key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)
                || style.SettableFields.ContainsKey(key[TextClipStyles.ArgumentPrefix.Length..]);
            arguments.RestoreStaticValues(arguments.StaticValues.Where(p => Valid(p.Key)).ToDictionary(p => p.Key,
                p => p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)
                    ? TextClipStyles.ReadValue(style, p.Key[TextClipStyles.ArgumentPrefix.Length..]) : p.Value));
            arguments.AnchorsBindingState = arguments.AnchorsBindingState.Where(p => Valid(p.Key)).ToDictionary();
            arguments.MetaData[TextClipStyles.FromKey] = style.FromPlugin;
            arguments.MetaData[TextClipStyles.TypeKey] = style.TypeName;
        }
        clip.EffectProviders = providers.Values.Select(EffectBindingHelper.SerializeProvider).ToArray();
    }

    #endregion

    #region Clip properties and sources

    private static readonly Guid GuiBatchCropId = new("a3a744cc-53b7-4d5e-8dd5-4c66077d9401");
    private static double GuiBatchNumber(Dictionary<string, object>? data, string key, double fallback = 0)
        => data?.TryGetValue(key, out var value) == true && double.TryParse(value?.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : fallback;

    private object AddGuiBatchSourceClip(GuiProjectOperation operation, GuiEditArgs a, GuiBatchState batch)
    {
        var dto = NewGuiBatchClip(batch, a, operation == GuiProjectOperation.AddSolidColorClip ? ClipMode.SolidColorClip
            : operation == GuiProjectOperation.AddMaskClip ? ClipMode.MaskClip : ClipMode.VideoClip, "New Clip");
        if (operation == GuiProjectOperation.AddSolidColorClip)
        {
            foreach (var (key, channel) in new[] { ("Red", "R"), ("Green", "G"), ("Blue", "B") }) dto.MetaData![channel] = checked((ushort)a.Int(key, ushort.MaxValue));
            double alpha = a.Number("Alpha", 1);
            if (alpha is < 0 or > 1) throw new ArgumentException("Alpha must be between 0 and 1.");
            dto.MetaData!["A"] = (float)alpha;
            dto.MetaData["SolidColorOutputWidth"] = dto.TargetWidth;
            dto.MetaData["SolidColorOutputHeight"] = dto.TargetHeight;
            dto.MetaData["SolidColorUseFixedOutputSize"] = true;
        }
        else if (operation == GuiProjectOperation.AddMaskClip)
        {
            _ = PluginManager.CreateMaskSource(a.String("SourceType")!);
            dto.MetaData![MaskClip.SourceTypeKey] = a.String("SourceType")!;
            dto.MetaData["AllowFreeScaleResize"] = true;
            ApplyGuiBatchSourceArguments(dto, a);
        }
        else dto.FilePath = EmptyVideoSource.CreatePath(dto.TargetWidth, dto.TargetHeight);
        batch.Put(dto);
        return GuiClipSnapshot(dto);
    }

    private void ApplyGuiBatchSourceArguments(ClipDraftDTO dto, GuiEditArgs a)
    {
        dto.MetaData ??= new();
        if (a.Has("MaskSourceType"))
        {
            _ = PluginManager.CreateMaskSource(a.String("MaskSourceType")!);
            dto.MetaData[MaskClip.SourceTypeKey] = a.String("MaskSourceType")!;
        }
        if (a.Has("SourceArguments"))
            foreach (var (key, value) in a.Fields("SourceArguments"))
                dto.MetaData[MaskClip.SourceArgumentKeyPrefix + key] = value;

    }

    private object ExecuteGuiBatchProperties(GuiProjectOperation operation, GuiEditArgs a, GuiBatchState batch)
    {
        var clip = batch.Edit(a.Guid("ClipId"));
        clip.MetaData ??= new();
        if (operation is GuiProjectOperation.GetClipGeometry or GuiProjectOperation.SetClipGeometry)
        {
            if (clip.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip) throw new ArgumentException("Clip has no picture geometry.");
            var providers = CopyGuiEffectProviders(new GuiEffectClip(clip));
            providers.TryGetValue(GuiBatchCropId, out var crop);
            int width = clip.TargetWidth > 0 ? clip.TargetWidth : batch.Project.RelativeWidth;
            int height = clip.TargetHeight > 0 ? clip.TargetHeight : batch.Project.RelativeHeight;
            double Field(string key, double fallback) => crop?.Fields.TryGetValue(key, out var field) == true
                ? Convert.ToDouble(EffectParamConvert.Normalize(field is StaticEffectArgumentField s ? s.Value
                    : field is DynamicEffectParamField d ? d.StaticFallbackValue : field.DefaultValue), CultureInfo.InvariantCulture) : fallback;
            bool direct = SoundTrackMetadata.ReadBool(clip.MetaData, "__Internal_DirectCropEnabled__");
            bool enabled = direct || crop?.Enabled == true;
            int x = direct ? clip.StartingX : (int)Field("StartX", 0), y = direct ? clip.StartingY : (int)Field("StartY", 0);
            int cw = direct ? (int)GuiBatchNumber(clip.MetaData, "__Internal_DirectCropWidth__", width) : (int)Field("Width", width);
            int ch = direct ? (int)GuiBatchNumber(clip.MetaData, "__Internal_DirectCropHeight__", height) : (int)Field("Height", height);
            float angle = direct ? 0 : (float)Field("Angle", 0);
            if (operation == GuiProjectOperation.SetClipGeometry)
            {
                if (new[] { "CropEnabled", "CropXPixels", "CropYPixels", "CropWidthPixels", "CropHeightPixels", "CropRotationDegrees" }.Any(a.Has))
                {
                    enabled = a.Bool("CropEnabled", enabled); x = a.Int("CropXPixels", x); y = a.Int("CropYPixels", y);
                    cw = a.Int("CropWidthPixels", cw); ch = a.Int("CropHeightPixels", ch); angle = (float)a.Number("CropRotationDegrees", angle);
                    if (x < 0 || y < 0 || cw <= 0 || ch <= 0 || !float.IsFinite(angle)) throw new ArgumentException("Invalid crop geometry.");
                    bool add = crop is null;
                    crop ??= EffectServices.GetAvailableEffectProviders()["Crop"]();
                    crop.Id = GuiBatchCropId; crop.Enabled = enabled;
                    ApplyGuiProviderFields(crop, new() { ["StartX"] = x, ["StartY"] = y, ["Width"] = cw, ["Height"] = ch, ["Angle"] = angle }, false);
                    foreach (string key in new[] { "StartX", "StartY", "Width", "Height", "Angle" }) crop.ClearFieldBinding(key);
                    providers[crop.Id] = crop;
                    if (add) EffectBindingHelper.AutoConnectProviderToInput(providers, crop);
                    clip.StartingX = clip.StartingY = 0;
                    foreach (string key in new[] { "__Internal_DirectCropEnabled__", "__Internal_DirectCropWidth__", "__Internal_DirectCropHeight__" }) clip.MetaData.Remove(key);
                    if (enabled) { clip.TargetWidth = cw; clip.TargetHeight = ch; }
                }
                if (a.Has("WidthPixels")) clip.TargetWidth = a.Int("WidthPixels");
                if (a.Has("HeightPixels")) clip.TargetHeight = a.Int("HeightPixels");
                if (a.Has("XPixels")) clip.TargetX = a.Int("XPixels");
                if (a.Has("YPixels")) clip.TargetY = a.Int("YPixels");
                if (a.Has("RotationDegrees")) clip.Rotation = VideoClipRotation.Normalize((float)a.Number("RotationDegrees"));
                if (a.Has("Opacity"))
                {
                    float opacity = (float)a.Number("Opacity");
                    if (!float.IsFinite(opacity) || opacity < 0 || opacity > 1) throw new ArgumentException("Invalid opacity.");
                    clip.Opacity = opacity;
                }
                if (a.Has("WidthPixels") && clip.TargetWidth <= 0 || a.Has("HeightPixels") && clip.TargetHeight <= 0 || !float.IsFinite(clip.Rotation)) throw new ArgumentException("Invalid clip geometry.");
                foreach (var arguments in providers.Values.OfType<ClipArgumentProvider>())
                {
                    var fields = new[] { ("XPixels", "TargetX"), ("YPixels", "TargetY"), ("WidthPixels", "TargetWidth"), ("HeightPixels", "TargetHeight"), ("RotationDegrees", "Rotation"), ("Opacity", "Opacity") }
                        .Where(p => a.Has(p.Item1)).Select(p => p.Item2).ToHashSet();
                    arguments.RestoreStaticValues(arguments.StaticValues.Where(p => !fields.Contains(p.Key)).ToDictionary());
                    foreach (string key in fields) arguments.ClearFieldBinding(key);
                }
                clip.EffectProviders = providers.Values.Select(EffectBindingHelper.SerializeProvider).ToArray();
                if (a.Has("CropEnabled") || a.Has("CropXPixels") || a.Has("CropYPixels") || a.Has("CropWidthPixels") || a.Has("CropHeightPixels") || a.Has("CropRotationDegrees"))
                    clip.Effects = clip.Effects?.Where(e => e.Name != "__Internal_Crop__" && e.BindedEffectGroupID != GuiBatchCropId.ToString()).ToArray();
            }
            return new { ClipId = clip.Id, WidthPixels = clip.TargetWidth > 0 ? clip.TargetWidth : batch.Project.RelativeWidth,
                HeightPixels = clip.TargetHeight > 0 ? clip.TargetHeight : batch.Project.RelativeHeight, AutomaticWidth = clip.TargetWidth <= 0,
                AutomaticHeight = clip.TargetHeight <= 0, XPixels = clip.TargetX, YPixels = clip.TargetY, RotationDegrees = clip.Rotation, clip.Opacity,
                CropEnabled = enabled, CropXPixels = x, CropYPixels = y, CropWidthPixels = cw, CropHeightPixels = ch, CropRotationDegrees = angle };
        }
        var audio = clip.ClipType == ClipMode.AudioClip ? clip : Guid.TryParse(clip.BindedSoundTrack, out var audioId) ? batch.Clips.GetValueOrDefault(audioId) : null;
        Guid? detached = null;
        if (operation == GuiProjectOperation.SetClipProperties)
        {
            if (new[] { "TargetDecoder", "HDRBrightnessOffset" }.Any(a.Has) && clip.ClipType != ClipMode.VideoClip) throw new ArgumentException("Video properties require a video clip.");
            if (new[] { "Red", "Green", "Blue", "Alpha" }.Any(a.Has) && clip.ClipType != ClipMode.SolidColorClip) throw new ArgumentException("Color channels require a solid color clip.");
            if (new[] { "MaskSourceType", "SourceArguments" }.Any(a.Has) && clip.ClipType != ClipMode.MaskClip) throw new ArgumentException("Mask properties require a mask clip.");
            if (new[] { "AudioEnabled", "AudioVolume", "DetachAudio" }.Any(a.Has) && audio is null) throw new ArgumentException("Clip has no audio track.");
            if (a.Has("Name")) clip.Name = a.String("Name") ?? throw new ArgumentException("Name cannot be null.");
            if (a.Has("ClipColor")) clip.MetaData["ClipColor"] = string.IsNullOrWhiteSpace(a.String("ClipColor")) ? "" : Color.FromArgb(a.String("ClipColor")!).ToArgbHex();
            foreach (string key in new[] { "AllowFreeScaleResize", "ExtendToWholeDraft" }) if (a.Has(key)) clip.MetaData[key] = a.Bool(key);
            if (a.Bool("ExtendToWholeDraft") && (!clip.IsInfiniteLength || clip.LayerIndex < SubTrackOffset || batch.Clips.Values.Any(c => c.Id != clip.Id && c.LayerIndex == clip.LayerIndex && c.ShouldDisplayInUI)))
                throw new ArgumentException("Extending to the whole draft requires an infinite clip alone on a subtrack.");
            if (a.Has("TargetDecoder"))
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(a.String("TargetDecoder"));
                if (clip.FilePath?.StartsWith('#') == true) throw new ArgumentException("Generated sources select their own decoder.");
                clip.MetaData["TargetDecoder"] = a.String("TargetDecoder")!; clip.MetaData.Remove("targetdecoder");
            }
            if (a.Has("HDRBrightnessOffset"))
            {
                double value = a.Number("HDRBrightnessOffset");
                if (value is < -1 or > 1) throw new ArgumentException("HDRBrightnessOffset must be between -1 and 1.");
                clip.MetaData["HDRBrightnessOffset"] = value;
            }
            foreach (var (key, channel) in new[] { ("Red", "R"), ("Green", "G"), ("Blue", "B") }) if (a.Has(key)) clip.MetaData[channel] = checked((ushort)a.Int(key));
            if (a.Has("Alpha"))
            {
                double value = a.Number("Alpha");
                if (value is < 0 or > 1) throw new ArgumentException("Alpha must be between 0 and 1.");
                clip.MetaData["A"] = (float)value;
            }
            if (a.Has("AntiAliasMode"))
            {
                if (clip.ClipType is not (ClipMode.TextClip or ClipMode.SubtitleClip or ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip)) throw new ArgumentException("Clip does not support vector antialiasing.");
                string mode = new[] { "Default", "None", "SSAA2x", "SSAA4x", "SSAA8x" }.FirstOrDefault(s => s.Equals(a.String("AntiAliasMode"), StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("Invalid AntiAliasMode.");
                clip.MetaData["VectorAntiAliasMode"] = mode == "Default" ? "" : mode;
            }
            if (a.Has("MaskSourceType") || a.Has("SourceArguments")) ApplyGuiBatchSourceArguments(clip, a);
            if (audio is not null && new[] { "AudioEnabled", "AudioVolume", "DetachAudio" }.Any(a.Has))
            {
                audio = batch.Edit(audio.Id); audio.MetaData ??= new();
                if (a.Has("AudioEnabled")) audio.MetaData[SoundTrackMetadata.EnabledKey] = a.Bool("AudioEnabled");
                if (a.Has("AudioVolume"))
                {
                    double volume = a.Number("AudioVolume");
                    if (volume is < 0 or > 1) throw new ArgumentException("AudioVolume must be between 0 and 1.");
                    audio.MetaData[SoundTrackMetadata.VolumeKey] = (float)volume;
                }
                if (a.Bool("DetachAudio"))
                {
                    if (clip.ClipType != ClipMode.VideoClip || !SoundTrackMetadata.ReadBool(audio.MetaData, SoundTrackMetadata.GeneratedFromVideoKey)) throw new ArgumentException("Only generated video audio can be detached.");
                    detached = audio.Id; clip.BindedSoundTrack = ""; clip.MetaData[SoundTrackMetadata.DetachedKey] = true;
                    audio.ShouldDisplayInUI = true; audio.MetaData.Remove(SoundTrackMetadata.GeneratedFromVideoKey);
                    audio.MetaData.Remove(SoundTrackMetadata.SourceClipIdKey);
                    int track = batch.Tracks.Where(t => t < SubTrackOffset).DefaultIfEmpty(-1).Max() + 1;
                    if (track >= SubTrackOffset) throw new InvalidOperationException("No main track is available for detached audio.");
                    batch.Tracks.Add(track);
                    audio.LayerIndex = audio.SubLayerIndex = (uint)track;
                }
            }
        }
        bool video = clip.ClipType == ClipMode.VideoClip, solid = clip.ClipType == ClipMode.SolidColorClip;
        return new { ClipId = clip.Id, clip.Name, Type = clip.ClipType.ToString(), ClipColor = clip.MetaData.GetValueOrDefault("ClipColor"),
            clip.FilePath, clip.IsInfiniteLength, SourceDurationFrames = clip.IsInfiniteLength ? null : clip.SourceDuration,
            AllowFreeScaleResize = SoundTrackMetadata.ReadBool(clip.MetaData, "AllowFreeScaleResize"), ExtendToWholeDraft = SoundTrackMetadata.ReadBool(clip.MetaData, "ExtendToWholeDraft"),
            TargetDecoder = video ? clip.MetaData.GetValueOrDefault("TargetDecoder")?.ToString() ?? "auto" : null, ResolvedDecoder = (string?)null,
            VideoDecoderOptions = video ? new[] { "auto", "DecoderContextFP16", "DecoderContextHWFP16", "HDRDecoderContextFP16" } : null,
            HDRBrightnessOffset = video ? (double?)GuiBatchNumber(clip.MetaData, "HDRBrightnessOffset") : null,
            AudioClipId = audio?.Id, AudioEnabled = audio is null ? (bool?)null : SoundTrackMetadata.ReadBool(audio.MetaData, SoundTrackMetadata.EnabledKey, true),
            AudioVolume = audio is null ? (float?)null : SoundTrackMetadata.ReadVolume(audio.MetaData), AudioDetached = SoundTrackMetadata.ReadBool(clip.MetaData, SoundTrackMetadata.DetachedKey),
            DetachedAudioClipId = detached, Red = solid ? (double?)GuiBatchNumber(clip.MetaData, "R", 65535) : null,
            Green = solid ? (double?)GuiBatchNumber(clip.MetaData, "G", 65535) : null, Blue = solid ? (double?)GuiBatchNumber(clip.MetaData, "B", 65535) : null,
            Alpha = solid ? (double?)GuiBatchNumber(clip.MetaData, "A", 1) : null,
            MaskSourceType = clip.ClipType == ClipMode.MaskClip ? clip.MetaData.GetValueOrDefault(MaskClip.SourceTypeKey)?.ToString() ?? "Blur" : null,
            SourceArguments = clip.ClipType == ClipMode.MaskClip ? (CopyGuiEffectProviders(new GuiEffectClip(clip)).Values.OfType<ClipArgumentProvider>().SingleOrDefault()
                ?? CreateGuiClipArguments(new GuiEffectClip(clip), Guid.NewGuid())).Fields.Values.Where(f => f.Id.StartsWith(MaskClip.ArgumentPrefix, StringComparison.Ordinal)).Select(GuiField).ToArray() : null,
            AntiAliasMode = clip.MetaData.GetValueOrDefault("VectorAntiAliasMode")?.ToString() is { Length: > 0 } aa ? aa : "Default" };
    }

    #endregion

    #region Subtitles and settings

    private static SubtitleData GuiSubtitleData(ClipDraftDTO clip)
    {
        if (clip.ClipType != ClipMode.SubtitleClip) throw new ArgumentException("Clip is not a subtitle clip.");
        return clip.MetaData?.TryGetValue(SubtitleData.MetadataKey, out var data) == true ? SubtitleData.Restore(data).Clone() : new();
    }

    private static object GuiSubtitleSnapshot(ClipDraftDTO clip)
    {
        var data = GuiSubtitleData(clip);
        return new { ClipId = clip.Id, clip.Name, TrackId = clip.LayerIndex, clip.StartFrame,
            DurationFrames = clip.Duration, SourceStartFrame = clip.RelativeStartFrame, CueCount = data.Cues.Count,
            Cues = data.Cues.OrderBy(c => c.StartMilliseconds).Select(c => GuiSubtitleCue(clip.Id, c)).ToArray() };
    }
    private object? ExecuteGuiBatchSubtitle(GuiProjectOperation operation, GuiEditArgs a, GuiBatchState batch)
    {
        if (operation == GuiProjectOperation.GetSubtitleClip)
            return batch.Clips.Values.Where(c => c.ClipType == ClipMode.SubtitleClip
                && (!a.Has("ClipId") || c.Id == a.Guid("ClipId")) && (!a.Has("TrackId") || c.LayerIndex == a.Int("TrackId")))
                .Select(GuiSubtitleSnapshot).ToArray();
        if (operation == GuiProjectOperation.AddSubtitleClip)
        {
            var data = ReadGuiSubtitles(a, new());
            var dto = NewGuiBatchClip(batch, a, ClipMode.SubtitleClip, a.Has("FilePath") ? Path.GetFileNameWithoutExtension(a.String("FilePath")) : "Subtitles");
            data.Style.FontSize = Math.Max(12, batch.Project.RelativeHeight * 48f / 1080);
            data.Style.StrokeThickness = Math.Max(1, batch.Project.RelativeHeight * 2f / 1080);
            data.BottomMargin = Math.Max(12, batch.Project.RelativeHeight * 60f / 1080);
            if (!a.Has("DurationFrames") && data.Cues.Count > 0)
                dto.Duration = Math.Max(1, SubtitleData.FrameAt(data.Cues.Max(c => c.EndMilliseconds), batch.Project.TargetFrameRate));
            if ((ulong)dto.StartFrame + dto.Duration > int.MaxValue) throw new ArgumentException("Subtitle clip exceeds the timeline range.");
            dto.MetaData![SubtitleData.MetadataKey] = data;
            batch.Put(dto);
            return GuiSubtitleSnapshot(dto);
        }
        var clip = batch.Edit(a.Guid("ClipId"));
        var subtitles = GuiSubtitleData(clip);
        if (operation == GuiProjectOperation.GetSubtitleCue)
            return subtitles.Cues.Where(c => !a.Has("CueId") || c.Id == a.Guid("CueId"))
                .OrderBy(c => c.StartMilliseconds).Select(c => GuiSubtitleCue(clip.Id, c)).ToArray();
        SubtitleCue? edited = null;
        if (operation == GuiProjectOperation.SetSubtitleClip) subtitles = ReadGuiSubtitles(a, subtitles);
        else if (operation == GuiProjectOperation.AddSubtitleCue)
        {
            edited = new() { StartMilliseconds = a.Long("StartMilliseconds"), EndMilliseconds = a.Long("EndMilliseconds"), Markdown = a.String("Markdown", "")! };
            subtitles.Cues.Add(edited);
        }
        else
        {
            edited = subtitles.Cues.SingleOrDefault(c => c.Id == a.Guid("CueId")) ?? throw new KeyNotFoundException("Subtitle cue not found.");
            if (operation == GuiProjectOperation.RemoveSubtitleCue) subtitles.Cues.Remove(edited);
            else
            {
                if (a.Has("StartMilliseconds")) edited.StartMilliseconds = a.Long("StartMilliseconds");
                if (a.Has("EndMilliseconds")) edited.EndMilliseconds = a.Long("EndMilliseconds");
                if (a.Has("Markdown")) edited.Markdown = a.String("Markdown") ?? "";
            }
        }
        ValidateGuiSubtitles(subtitles);
        var updated = clip;
        if (a.Bool("FitLength") && subtitles.Cues.Count > 0)
        {
            uint end = SubtitleData.FrameAt(subtitles.Cues.Max(c => c.EndMilliseconds), batch.Project.TargetFrameRate);
            if (end <= clip.RelativeStartFrame) throw new ArgumentException("Subtitles end before the clip's source start.");
            uint length = end - clip.RelativeStartFrame;
            if ((ulong)clip.StartFrame + length > int.MaxValue)
                throw new ArgumentException("Subtitle clip exceeds the timeline range.");
            updated.Duration = length;
        }
        updated.MetaData![SubtitleData.MetadataKey] = subtitles;
        batch.Put(updated);
        return edited is not null ? GuiSubtitleCue(clip.Id, edited) : GuiSubtitleSnapshot(clip);
    }
    #endregion

    #region Timeline and transforms

    private static uint GuiBatchDuration(ClipDraftDTO clip, uint fps)
        => TimelineEditing.EffectiveDuration(clip, fps, projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance);
    private static TransformClipInfo[] GuiBatchTransformInfos(GuiBatchState batch, bool audio) => batch.Clips.Values
        .Where(c => audio ? c.ClipType == ClipMode.AudioClip : c.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip or ClipMode.TransformClip))
        .Select(c => new TransformClipInfo(c.Id, c.StartFrame, GuiBatchDuration(c, batch.Project.TargetFrameRate),
            c.LayerIndex, c.SubLayerIndex, c.EffectProviders ?? [])).ToArray();

    private static object? GuiBatchTransformSnapshot(GuiBatchState batch, ClipDraftDTO clip, TransformSide side)
    {
        var infos = GuiBatchTransformInfos(batch, clip.ClipType == ClipMode.AudioClip);
        if (TransformProcessing.Find(infos, clip.Id, side) is not { } found) return null;
        var provider = EffectBindingHelper.MigrateToEffectProviders([found.Provider], null)[found.Provider.Id];
        var mode = TransformProcessing.ReadEnum<TransformInputMode>(provider.MetaData, TransformProcessing.ModeKey);
        return new { ClipId = clip.Id, OwnerClipId = found.Owner.Id, ProviderId = provider.Id, Side = side.ToString(), provider.TypeName,
            provider.Name, provider.Enabled, NeighborClipId = mode == TransformInputMode.TwoInput
                ? (Guid?)(found.Owner.Id == clip.Id ? TransformProcessing.ReadNextClip(provider.MetaData) : found.Owner.Id) : null,
            InputMode = mode.ToString(), DurationFrames = TransformProcessing.ReadDuration(provider.MetaData),
            RenderOrder = TransformProcessing.ReadEnum<TransformRenderOrder>(provider.MetaData, TransformProcessing.OrderKey).ToString(),
            ResolvedDurationFrames = TransformProcessing.Resolve(infos, clip.Id, side)?.Duration ?? 0, Provider = GuiProvider(provider, found.Owner.Id) };
    }

    private object? ExecuteGuiBatchTransform(GuiProjectOperation operation, GuiEditArgs a, GuiBatchState batch)
    {
        var clip = batch.Read(a.Guid("ClipId"));
        if (clip.ClipType is ClipMode.MarkingClip or ClipMode.TransformClip) throw new ArgumentException("Clip does not support transforms.");
        var side = a.Enum<TransformSide>("Side");
        if (operation == GuiProjectOperation.GetClipTransform)
            return (a.Has("Side") ? new[] { side } : Enum.GetValues<TransformSide>()).Select(s => GuiBatchTransformSnapshot(batch, clip, s)).Where(s => s is not null).ToArray();
        var infos = GuiBatchTransformInfos(batch, clip.ClipType == ClipMode.AudioClip);
        var existing = TransformProcessing.Find(infos, clip.Id, side);
        if (operation == GuiProjectOperation.RemoveClipTransform)
        {
            if (existing is not { } old) throw new KeyNotFoundException("Clip transform not found.");
            batch.Edit(old.Owner.Id).EffectProviders = batch.Read(old.Owner.Id).EffectProviders!.Where(p => p.Id != old.Provider.Id).ToArray();
            return null;
        }
        IEffectProvider provider;
        if (existing is { } saved && (!a.Has("TypeName") || saved.Provider.TypeName == a.String("TypeName")))
            provider = EffectBindingHelper.MigrateToEffectProviders([CloneGuiData(saved.Provider)], null)[saved.Provider.Id];
        else if (TransformServices.GetAvailableTransforms(clip.ClipType == ClipMode.AudioClip).TryGetValue(a.String("TypeName") ?? "", out var factory))
        { provider = factory(); provider.Id = Guid.NewGuid(); }
        else throw new ArgumentException("Specify an available transform TypeName.");
        ApplyGuiProviderFields(provider, a.Fields(), a.Bool("ResetToDefaults"));
        var own = infos.Single(c => c.Id == clip.Id);
        var neighbor = infos.Where(c => c.Id != clip.Id && c.Layer == own.Layer && c.SubLayer == own.SubLayer
            && (side == TransformSide.Left ? c.End == own.Start : c.Start == own.End)).OrderBy(c => c.Id).Select(c => (TransformClipInfo?)c).FirstOrDefault();
        var transform = TransformServices.Create(provider);
        TransformInputMode mode;
        try
        {
            mode = a.Enum("InputMode", existing is { } previous ? TransformProcessing.ReadEnum<TransformInputMode>(previous.Provider.MetaData, TransformProcessing.ModeKey)
                : neighbor is not null && transform.Definition.HasFlag(TransformDefinition.SupportTwoInput) ? TransformInputMode.TwoInput : TransformInputMode.OneInput);
            if (!transform.Definition.HasFlag(clip.ClipType == ClipMode.AudioClip ? TransformDefinition.Audio : TransformDefinition.Clip)
                || !transform.Definition.HasFlag(mode == TransformInputMode.TwoInput ? TransformDefinition.SupportTwoInput : TransformDefinition.SupportOneInput)
                || mode == TransformInputMode.TwoInput && neighbor is null) throw new ArgumentException("Transform input mode or neighboring clips are incompatible.");
        }
        finally { (transform as IDisposable)?.Dispose(); }
        uint duration = a.UInt("DurationFrames", existing is { } previousDuration ? TransformProcessing.ReadDuration(previousDuration.Provider.MetaData) : Math.Max(1u, batch.Project.TargetFrameRate / 2));
        if (duration == 0 || duration > int.MaxValue) throw new ArgumentException("Invalid transform duration.");
        var order = a.Enum("RenderOrder", existing is { } previousOrder ? TransformProcessing.ReadEnum<TransformRenderOrder>(previousOrder.Provider.MetaData, TransformProcessing.OrderKey) : TransformServices.DefaultRenderOrder);
        provider.Enabled = a.Bool("Enabled", provider.Enabled);
        Guid ownerId = mode == TransformInputMode.TwoInput && side == TransformSide.Left ? neighbor!.Value.Id : clip.Id;
        TransformProcessing.Configure(provider, mode == TransformInputMode.TwoInput ? TransformSide.Right : side, mode, duration,
            mode == TransformInputMode.TwoInput ? side == TransformSide.Left ? clip.Id : neighbor!.Value.Id : Guid.Empty, order);
        var replaced = new HashSet<Guid>();
        if (existing is { } replacedEdge) replaced.Add(replacedEdge.Provider.Id);
        if (mode == TransformInputMode.TwoInput && TransformProcessing.Find(infos, neighbor!.Value.Id, side == TransformSide.Left ? TransformSide.Right : TransformSide.Left) is { } other) replaced.Add(other.Provider.Id);
        var candidate = EffectBindingHelper.SerializeProvider(provider);
        var proposed = infos.Select(c => c with { Providers = c.Providers.Where(p => !replaced.Contains(p.Id)).Concat(c.Id == ownerId ? new[] { candidate } : []).ToArray() }).ToArray();
        if (TransformProcessing.Resolve(proposed, clip.Id, side) is not { Duration: > 0 } resolved) throw new ArgumentException("Transform cannot be placed on this edge.");
        provider.MetaData[TransformProcessing.DurationKey] = resolved.Duration;
        foreach (var info in infos.Where(c => c.Id == ownerId || c.Providers.Any(p => replaced.Contains(p.Id))))
            batch.Edit(info.Id).EffectProviders = info.Providers.Where(p => !replaced.Contains(p.Id))
                .Concat(info.Id == ownerId ? new[] { EffectBindingHelper.SerializeProvider(provider) } : []).ToArray();
        return GuiBatchTransformSnapshot(batch, clip, side);
    }

    #endregion

    #region Audio

    private static void SyncGuiBatchAudio(GuiBatchState batch, ClipDraftDTO video)
    {
        if (video.ClipType != ClipMode.VideoClip || SoundTrackMetadata.ReadBool(video.MetaData, SoundTrackMetadata.DetachedKey)) return;
        ClipDraftDTO? audio = Guid.TryParse(video.BindedSoundTrack, out var id) ? batch.Clips.GetValueOrDefault(id) : null;
        if (audio is not null && !SoundTrackMetadata.ReadBool(audio.MetaData, SoundTrackMetadata.GeneratedFromVideoKey)) return;
        video.MetaData ??= new();
        if (audio is null)
        {
            string? path = video.FilePath;
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith('#')) return;
            if (path.StartsWith('$')) path = batch.Assets.GetValueOrDefault(path[1..])?.Path;
            if (path is not null) path = batch.PendingFiles.GetValueOrDefault(path, path);
            if (!File.Exists(path)) return;
            bool hasAudio = false;
            try
            {
                using var source = PluginManager.CreateAudioSource(path!);
                hasAudio = source.SamplePerSecond > 0;
            }
            catch (Exception ex) { LogDiagnostic($"No audio stream was found for batch clip {video.Id}: {ex.Message}"); }
            video.MetaData[SoundTrackMetadata.ProbeSourceKey] = video.FilePath!;
            video.MetaData[SoundTrackMetadata.ProbeHasStreamKey] = hasAudio;
            if (!hasAudio) return;
            audio = new()
            {
                Id = Guid.NewGuid(), Name = video.Name + "'s Audio", ClipType = ClipMode.AudioClip,
                TypeName = nameof(SoundTrackToClipWrapper), FromPlugin = video.FromPlugin, MetaData = new()
                {
                    [SoundTrackMetadata.GeneratedFromVideoKey] = true,
                    [SoundTrackMetadata.SourceClipIdKey] = video.Id.ToString("D"),
                    [SoundTrackMetadata.EnabledKey] = true, [SoundTrackMetadata.VolumeKey] = 1f,
                },
            };
        }
        var node = JsonSerializer.SerializeToNode(audio, savingOpts)!;
        node["RelativeStartFrame"] = video.RelativeStartFrame;
        audio = node.Deserialize<ClipDraftDTO>(savingOpts)!;
        audio.FilePath = video.FilePath; audio.StartFrame = video.StartFrame; audio.Duration = video.Duration;
        audio.LayerIndex = video.LayerIndex; audio.SubLayerIndex = video.SubLayerIndex;
        audio.FrameTime = video.FrameTime; audio.SourceDuration = video.SourceDuration;
        audio.IsInfiniteLength = video.IsInfiniteLength; audio.ShouldDisplayInUI = false;
        video.BindedSoundTrack = audio.Id.ToString("D");
        batch.Put(audio);
    }

    #endregion
}
