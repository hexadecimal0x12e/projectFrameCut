using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService
{
    private sealed class ProjectEditBatch(Guid id, Guid owner, ProjectEditWorkspace workspace, ApplyDraftStateRequest? basis)
    {
        internal Guid Id { get; } = id;
        internal Guid Owner { get; } = owner;
        internal ProjectEditWorkspace Workspace { get; set; } = workspace;
        internal Guid SnapshotId { get; } = workspace.Draft.SnapshotID;
        internal string InitialSettings { get; } = Encode(ProjectSettingsSnapshot.Capture(workspace.Project));
        internal HashSet<Guid> InitialClipIds { get; } = workspace.Draft.Clips.Select(c => c.Id).ToHashSet();
        internal List<AssetPathEntry>? GlobalAssets { get; } = basis?.GlobalAssets;
        internal long StageRevision { get; set; }
        internal int OperationCount { get; set; }
    }

    private ProjectEditBatch? _projectEditBatch;
    private (Guid Id, Guid Owner, ProjectEditResponse Response)? _completedProjectEditBatch;
    internal bool HasProjectEditBatch => _projectEditBatch is not null;

    internal async Task<ProjectEditResponse> StartProjectEditBatchAsync(ProjectEditBatchRequest request,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireWritable();
        RequireMaster(caller ?? Sessions.DefaultOwner, "start a project edit batch");
        if (ClipLocks.HasAnyLock) throw ClipLocks.CreateAnyLockConflictException("start a project edit batch");
        if (request.Owner == Guid.Empty || request.Id == Guid.Empty) throw new ArgumentException("Batch and connection IDs are required.");
        if (_projectEditBatch is not null || _completedProjectEditBatch?.Id == request.Id)
            throw new InvalidOperationException("Use a new batch ID after the active batch has finished.");
        await BeginBatchAsync(request.Id).ConfigureAwait(false);
        var workspace = CreateEditWorkspace(request.Draft, request.Tracks);
        workspace.WrapSoundtracks();
        _projectEditBatch = new(request.Id, request.Owner, workspace, request.Draft);
        return BatchResponse(_projectEditBatch);
    }

    internal ProjectEditResponse ReadProjectEditBatch(ProjectEditBatchRequest request)
        => BatchResponse(RequireProjectEditBatch(request.Id, request.Owner));

    internal ProjectEditResponse StageProjectEditBatch(ProjectEditBatchRequest request)
    {
        var batch = RequireProjectEditBatch(request.Id, request.Owner);
        if (request.StageRevision != batch.StageRevision) throw new InvalidOperationException("The staged draft has changed.");
        batch.Workspace = CreateEditWorkspace(request.Draft ?? throw new ArgumentException("A staged draft is required."),
            request.Tracks, new(request.PendingFiles));
        batch.StageRevision++;
        batch.OperationCount++;
        return BatchResponse(batch);
    }

    internal async Task<ProjectEditResponse> CompleteProjectEditBatchAsync(ProjectEditBatchRequest request,
        IProjectEditingRuntime? runtime, CancellationToken ct, EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireMaster(caller ?? Sessions.DefaultOwner, "complete a project edit batch");
        if (_completedProjectEditBatch is { } completed && completed.Id == request.Id && completed.Owner == request.Owner)
            return completed.Response;
        var batch = RequireProjectEditBatch(request.Id, request.Owner);
        var workspace = batch.Workspace.Copy();
        if (batch.OperationCount > 0)
        {
            if (request.AsClipGroup)
            {
                var ids = workspace.Draft.Clips.Where(c => c.ShouldDisplayInUI && !batch.InitialClipIds.Contains(c.Id)).Select(c => c.Id).ToArray();
                if (ids.Length >= 2) _ = TimelineEditing.Join(workspace, ids, "Group", runtime);
            }
            await PrepareBatchAsync(new() { SnapshotId = batch.SnapshotId, ProjectSettingsJson = batch.InitialSettings }).ConfigureAwait(false);
            workspace.NormalizeSoundtracks();
            var payload = workspace.Capture(request.Change, runtime);
            payload.BatchId = batch.Id;
            payload.GlobalAssets = batch.GlobalAssets ?? _globalAssets;
            var files = await CopyProjectEditFilesAsync(workspace, ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await CommitBatchAsync(payload).ConfigureAwait(false);
            }
            catch
            {
                DeleteProjectEditFiles(files);
                throw;
            }
            try { await FinalizeBatchAsync(batch.Id).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Finalize project batch history"); }
        }
        var response = new ProjectEditResponse
        {
            State = GetState(batch.OperationCount > 0), Tracks = workspace.Tracks.Order().ToList(),
            OperationCount = batch.OperationCount, Saved = batch.OperationCount > 0
        };
        _completedProjectEditBatch = (batch.Id, batch.Owner, response);
        _projectEditBatch = null;
        return response;
    }

    internal ProjectEditResponse CancelProjectEditBatch(ProjectEditBatchRequest request,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireMaster(caller ?? Sessions.DefaultOwner, "cancel a project edit batch");
        if (_completedProjectEditBatch is { } completed && completed.Id == request.Id && completed.Owner == request.Owner)
            return completed.Response;
        _ = RequireProjectEditBatch(request.Id, request.Owner);
        var response = new ProjectEditResponse { State = GetState(), Cancelled = true };
        _completedProjectEditBatch = (request.Id, request.Owner, response);
        _projectEditBatch = null;
        return response;
    }

    internal async Task<ProjectEditResponse> ExecuteProjectEditAsync(ProjectEditRequest request, EffectEditingService effects,
        IProjectEditingRuntime? runtime, CancellationToken ct, EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireWritable();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        ResolveAssetState(request.Basis);
        using var parameters = JsonDocument.Parse(request.ParametersJson);
        var globalAssets = _assetLibrary?.ReadGlobalAssets().Where(a => !string.IsNullOrWhiteSpace(a.AssetId))
            .DistinctBy(a => a.AssetId).ToDictionary(a => a.AssetId!) ?? [];
        if (request.BatchId != Guid.Empty)
        {
            RequireMaster(effectiveCaller, "edit a project batch");
            var batch = RequireProjectEditBatch(request.BatchId, request.Owner);
            var workspace = batch.Workspace.Copy();
            var result = request.Kind is ProjectEditKind.ImportProjectAsset or ProjectEditKind.RemoveProjectAsset
                ? await EditStagedAssetAsync(workspace, request.Kind, parameters.RootElement, ct).ConfigureAwait(false)
                : workspace.Execute(request.Kind, parameters.RootElement, _storage!.Root, runtime, globalAssets, effects);
            workspace.WrapSoundtracks();
            ct.ThrowIfCancellationRequested();
            batch.Workspace = workspace;
            batch.StageRevision++;
            batch.OperationCount++;
            var response = BatchResponse(batch);
            response.ResultJson = Encode(result);
            return response;
        }
        if (request.Kind is ProjectEditKind.SetSettings or ProjectEditKind.SetTrackMuted or ProjectEditKind.RemoveTrack)
            RequireMaster(effectiveCaller, $"execute {request.Kind}");
        if (_projectEditBatch is not null || _batch is not null) throw new InvalidOperationException("A project batch is active.");

        if (effectiveCaller.Role == EditingSessionRole.Slave)
        {
            var ws = GetOrCreateSlaveWorkspace(effectiveCaller);
            if (request.SessionId != Guid.Empty && request.SessionId != _sessionId
                || request.ExpectedRevision > 0
                    && (request.ExpectedRevision > ws.Revision || request.ExpectedRevision < ws.LastContentRevision))
                throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "The project revision has changed." });

            var slaveEdit = CreateEditWorkspace(request.Basis, request.Tracks, sourceProject: ws.Project, sourceDraft: ws.Draft, sourceAssets: ws.Assets);
            foreach (var clip in slaveEdit.Draft.Clips) TimelineEditing.NormalizeFrameSemantics(clip, slaveEdit.Project.TargetFrameRate);
            if (NeedsWrappedSoundtracks(request.Kind)) slaveEdit.WrapSoundtracks();
            var slaveValue = slaveEdit.Execute(request.Kind, parameters.RootElement, _storage!.Root, runtime, globalAssets, effects);
            slaveEdit.NormalizeSoundtracks();
            var slaveUpdated = slaveEdit.Capture(request.Change ?? request.Basis?.Change, runtime);
            slaveUpdated.GlobalAssets = request.Basis?.GlobalAssets ?? ws.GlobalAssets;
            var (slaveNextProject, slaveNextDraft, slaveNextAssets) = DecodeDraft(slaveUpdated, validateLengths: true, baseProject: ws.Project, baseDraft: ws.Draft);
            var slaveDiff = ClipLocks.ComputeDiff(ws.Project, ws.Draft, ws.Assets, slaveNextProject, slaveNextDraft, slaveNextAssets);
            _ = ClipLocks.ValidateAndClassify(effectiveCaller, slaveDiff, slaveNextDraft, allowShadowEdit: ws.ShadowEditEnabled);
            var slaveCopied = await CopyProjectEditFilesAsync(slaveEdit, ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var slaveDomain = request.Kind switch
                {
                    ProjectEditKind.SetSettings => HistoryDomains.Project,
                    ProjectEditKind.ImportProjectAsset or ProjectEditKind.RemoveProjectAsset or ProjectEditKind.RelinkAsset => HistoryDomains.Asset,
                    _ => HistoryDomains.Timeline
                };
                await ApplyAsync(slaveUpdated, effectiveCaller, slaveDomain, $"ExecuteProjectEdit.{request.Kind}").ConfigureAwait(false);
            }
            catch
            {
                DeleteProjectEditFiles(slaveCopied);
                throw;
            }
            return new() { State = GetState(effectiveCaller, true), Tracks = slaveEdit.Tracks.Order().ToList(), ResultJson = Encode(slaveValue) };
        }

        if (request.SessionId != Guid.Empty && request.SessionId != _sessionId
            || request.ExpectedRevision > 0
                && (request.ExpectedRevision > _revision || request.ExpectedRevision < _lastContentRevision)
                && !(_resumedSession && request.ExpectedRevision < _revision))
            throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "The project revision has changed." });

        await FlushPendingSaveIfNeededAsync().ConfigureAwait(false);
        var edit = CreateEditWorkspace(request.Basis, request.Tracks);
        foreach (var clip in edit.Draft.Clips) TimelineEditing.NormalizeFrameSemantics(clip, edit.Project.TargetFrameRate);
        if (NeedsWrappedSoundtracks(request.Kind)) edit.WrapSoundtracks();
        var value = edit.Execute(request.Kind, parameters.RootElement, _storage!.Root, runtime, globalAssets, effects);
        edit.NormalizeSoundtracks();
        var updated = edit.Capture(request.Change ?? request.Basis?.Change, runtime);
        updated.GlobalAssets = request.Basis?.GlobalAssets ?? _globalAssets;
        var (nextProject, nextDraft, nextAssets) = DecodeDraft(updated, validateLengths: true);
        var diff = ClipLocks.ComputeDiff(_project, _draft, _assets, nextProject, nextDraft, nextAssets);
        _ = ClipLocks.ValidateAndClassify(effectiveCaller, diff, nextDraft);
        if (IsHistoryNeutralChange(_project, _draft, _assets, nextProject, nextDraft, nextAssets)
            && ProjectPropertiesChanged(_project, nextProject))
        {
            _project.Properties = new(nextProject.Properties);
            _project.UserDefinedProperties = new(nextProject.UserDefinedProperties);
            _globalAssets = updated.GlobalAssets;
            _preview = null;
            await WriteProjectMetadataDirectlyAsync(updateContentRevision: true).ConfigureAwait(false);
            return new() { State = GetState(true), Tracks = edit.Tracks.Order().ToList(), ResultJson = Encode(value) };
        }
        var copied = await CopyProjectEditFilesAsync(edit, ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            await ApplyAsync(updated, effectiveCaller).ConfigureAwait(false);
            if (!_lastApplySuppressedSnapshot)
            {
                CancelScheduledSave();
                _pendingChange = updated.Change ?? new() { ChangeReason = request.Kind.ToString() };
                var domain = request.Kind switch
                {
                    ProjectEditKind.SetSettings => HistoryDomains.Project,
                    ProjectEditKind.ImportProjectAsset or ProjectEditKind.RemoveProjectAsset or ProjectEditKind.RelinkAsset => HistoryDomains.Asset,
                    _ => HistoryDomains.Timeline
                };
                await SaveCoreAsync(noSlot: false, rpcDomain: domain, rpcOperation: $"ExecuteProjectEdit.{request.Kind}").ConfigureAwait(false);
                _pendingChange = null;
            }
        }
        catch
        {
            DeleteProjectEditFiles(copied);
            throw;
        }
        return new() { State = GetState(true), Tracks = edit.Tracks.Order().ToList(), ResultJson = Encode(value) };
    }

    private ProjectEditWorkspace CreateEditWorkspace(ApplyDraftStateRequest? basis, IEnumerable<int> tracks,
        Dictionary<string, string>? pendingFiles = null,
        ProjectJSONStructure? sourceProject = null, DraftStructureJSON? sourceDraft = null, List<AssetItem>? sourceAssets = null)
    {
        var refProject = sourceProject ?? _project;
        var refDraft = sourceDraft ?? _draft;
        var refAssets = sourceAssets ?? _assets;
        if (basis is not null)
        {
            var (project, draft, assets) = DecodeDraft(basis, validateLengths: false, baseProject: refProject, baseDraft: refDraft);
            return new(project, draft, assets, tracks, pendingFiles);
        }
        return new(Decode<ProjectJSONStructure>(Encode(refProject)), Decode<DraftStructureJSON>(Encode(refDraft)),
            Decode<List<AssetItem>>(Encode(refAssets)), tracks, pendingFiles);
    }

    internal async Task<EffectPanelResponse> HandleEffectPanelAsync(EffectPanelRequest request, EffectEditingService effects, bool edit,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        if (request.ClipId == Guid.Empty) return effects.Handle(request);
        RequireProject();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        var slaveWs = effectiveCaller.Role == EditingSessionRole.Slave ? GetOrCreateSlaveWorkspace(effectiveCaller) : null;
        if (edit)
        {
            RequireWritable();
            if (_projectEditBatch is not null || _batch is not null) throw new InvalidOperationException("A project batch is active.");
            if (slaveWs is not null)
                ClipLocks.EnsureCanMutate(effectiveCaller, [request.ClipId], slaveWs.Draft, creating: false, allowShadowEdit: slaveWs.ShadowEditEnabled);
            else
            {
                ClipLocks.EnsureCanMutate(effectiveCaller, [request.ClipId], _draft, creating: false);
                await FlushPendingSaveIfNeededAsync().ConfigureAwait(false);
            }
        }
        ResolveAssetState(request.Basis);
        var srcProject = slaveWs?.Project ?? _project;
        var srcDraft = slaveWs?.Draft ?? _draft;
        var srcAssets = slaveWs?.Assets ?? _assets;
        var workspace = request.Basis is not null
            ? CreateEditWorkspace(request.Basis, [], sourceProject: srcProject, sourceDraft: srcDraft, sourceAssets: srcAssets)
            : edit ? CreateEditWorkspace(null, [], sourceProject: srcProject, sourceDraft: srcDraft, sourceAssets: srcAssets)
                : new ProjectEditWorkspace(srcProject, srcDraft, srcAssets, []);
        var clip = workspace.Draft.Clips.FirstOrDefault(c => c.Id == request.ClipId);
        var audio = workspace.Draft.SoundTracks.FirstOrDefault(t => Guid.TryParse(t.Id, out var id) && id == request.ClipId);
        if (clip is null && audio is null)
        {
            if (!edit) return effects.Handle(request);
            throw new KeyNotFoundException("Clip not found.");
        }
        request.ProvidersJson = Encode(clip?.EffectProviders ?? audio?.EffectProviders);
        var response = effects.Handle(request);
        if (!edit || !response.Changed || !string.IsNullOrEmpty(response.ErrorMessage)) return response;
        var panel = Decode<EffectPanelSnapshot>(response.PanelJson);
        var providers = Decode<EffectProviderJSONStructure[]>(panel.ProvidersJson);
        if (clip is not null) clip.EffectProviders = providers;
        else audio!.EffectProviders = providers;
        var updated = new ApplyDraftStateRequest
        {
            ProjectJson = Encode(workspace.Project), TimelineJson = Encode(workspace.Draft), AssetsJson = Encode(workspace.Assets),
            GlobalAssets = request.Basis?.GlobalAssets ?? (slaveWs?.GlobalAssets ?? _globalAssets),
            RenderDuration = request.Basis?.RenderDuration ?? (slaveWs?.RenderDuration ?? _renderDuration),
            Change = request.Basis?.Change
        };
        var action = ReadEffectAction(request.ActionJson);
        var operation = action is null ? "ApplyClipEffectEdit" : $"ApplyClipEffectEdit.{action.Kind}";
        response.Version = await ApplyAsync(updated, effectiveCaller, HistoryDomains.Timeline, operation).ConfigureAwait(false);
        if (slaveWs is null && !_lastApplySuppressedSnapshot)
        {
            var detail = action is null || action.ProviderId == Guid.Empty
                ? request.ClipId.ToString("D")
                : action.FieldId is { } field
                    ? $"{request.ClipId:D}:{action.ProviderId:D}:{field}"
                    : $"{request.ClipId:D}:{action.ProviderId:D}";
            CancelScheduledSave();
            _pendingChange = updated.Change ?? new() { ChangeReason = operation, Detail = detail };
            await SaveCoreAsync(noSlot: false, rpcDomain: HistoryDomains.Timeline, rpcOperation: operation).ConfigureAwait(false);
            _pendingChange = null;
            response.Version = Version(true);
        }
        return response;
    }

    private static bool NeedsWrappedSoundtracks(ProjectEditKind kind) => kind switch
    {
        ProjectEditKind.SetSettings or ProjectEditKind.RemoveTrack or ProjectEditKind.SetTrackMuted
            or ProjectEditKind.RelinkAsset or ProjectEditKind.SetVectorDefinition
            or ProjectEditKind.ImportProjectAsset or ProjectEditKind.RemoveProjectAsset => false,
        _ => true
    };

    private static EffectEditAction? ReadEffectAction(string? actionJson)
    {
        if (string.IsNullOrWhiteSpace(actionJson)) return null;
        try { return JsonSerializer.Deserialize<EffectEditAction>(actionJson, EffectPanelSnapshot.JsonOptions); }
        catch (JsonException) { return null; }
    }

    internal async Task<EffectStageCopyResponse> HandleEffectStageCopyAsync(EffectStageCopyRequest request, EffectEditingService effects,
        EditingSessionRegistry.SessionRecord? caller = null)
    {
        RequireProject();
        RequireWritable();
        var effectiveCaller = caller ?? Sessions.DefaultOwner;
        var slaveWs = effectiveCaller.Role == EditingSessionRole.Slave ? GetOrCreateSlaveWorkspace(effectiveCaller) : null;
        if (_projectEditBatch is not null || _batch is not null) throw new InvalidOperationException("A project batch is active.");
        if (slaveWs is not null)
            ClipLocks.EnsureCanMutate(effectiveCaller, [request.TargetClipId], slaveWs.Draft, creating: false, allowShadowEdit: slaveWs.ShadowEditEnabled);
        else
        {
            ClipLocks.EnsureCanMutate(effectiveCaller, [request.TargetClipId], _draft, creating: false);
            await FlushPendingSaveIfNeededAsync().ConfigureAwait(false);
        }
        ResolveAssetState(request.Basis);
        var srcProject = slaveWs?.Project ?? _project;
        var srcDraft = slaveWs?.Draft ?? _draft;
        var srcAssets = slaveWs?.Assets ?? _assets;
        var workspace = request.Basis is not null
            ? CreateEditWorkspace(request.Basis, [], sourceProject: srcProject, sourceDraft: srcDraft, sourceAssets: srcAssets)
            : CreateEditWorkspace(null, [], sourceProject: srcProject, sourceDraft: srcDraft, sourceAssets: srcAssets);
        var source = workspace.Draft.Clips.FirstOrDefault(c => c.Id == request.SourceClipId)
            ?? throw new KeyNotFoundException("Source clip not found.");
        var target = workspace.Draft.Clips.FirstOrDefault(c => c.Id == request.TargetClipId)
            ?? throw new KeyNotFoundException("Target clip not found.");
        var stage = (EffectStage)request.Stage;
        if (!Enum.IsDefined(stage)) throw new ArgumentException("Invalid effect stage.");
        var result = effects.CopyStage(source, target, stage,
            request.TargetSupportedStages.Count > 0 ? request.TargetSupportedStages.Select(s => (EffectStage)s).ToArray() : null);
        target.EffectProviders = result.TargetProviders;
        target.MetaData ??= new();
        foreach (var (key, value) in result.MetadataChanges)
        {
            if (value is null) target.MetaData.Remove(key);
            else target.MetaData[key] = value;
        }
        var updated = new ApplyDraftStateRequest
        {
            ProjectJson = Encode(workspace.Project), TimelineJson = Encode(workspace.Draft), AssetsJson = Encode(workspace.Assets),
            GlobalAssets = request.Basis?.GlobalAssets ?? (slaveWs?.GlobalAssets ?? _globalAssets),
            RenderDuration = request.Basis?.RenderDuration ?? (slaveWs?.RenderDuration ?? _renderDuration),
            Change = request.Basis?.Change
        };
        var version = await ApplyAsync(updated, effectiveCaller, HistoryDomains.Timeline, "CopyClipEffectStage").ConfigureAwait(false);
        if (slaveWs is null && !_lastApplySuppressedSnapshot)
        {
            CancelScheduledSave();
            _pendingChange = updated.Change ?? new() { ChangeReason = "CopyClipEffectStage", Detail = $"{request.SourceClipId:D}->{request.TargetClipId:D}" };
            await SaveCoreAsync(noSlot: false, rpcDomain: HistoryDomains.Timeline, rpcOperation: "CopyClipEffectStage").ConfigureAwait(false);
            _pendingChange = null;
            version = Version(true);
        }
        return new()
        {
            TargetProvidersJson = Encode(result.TargetProviders),
            MetadataChangesJson = Encode(result.MetadataChanges),
            Version = version,
        };
    }

    private ProjectEditBatch RequireProjectEditBatch(Guid id, Guid owner)
    {
        RequireWritable();
        if (_projectEditBatch is not { } batch || batch.Id != id || batch.Owner != owner)
            throw new InvalidOperationException("No matching project batch is active.");
        return batch;
    }

    private ProjectEditResponse BatchResponse(ProjectEditBatch batch) => new()
    {
        State = new()
        {
            ProjectJson = Encode(batch.Workspace.Project), TimelineJson = Encode(batch.Workspace.Draft),
            AssetsJson = Encode(batch.Workspace.Assets), Version = Version(), ProjectRoot = _storage!.Root
        },
        Tracks = batch.Workspace.Tracks.Order().ToList(),
        PendingFiles = new(batch.Workspace.PendingFiles), StageRevision = batch.StageRevision,
        OperationCount = batch.OperationCount
    };

    private async Task<List<string>> CopyProjectEditFilesAsync(ProjectEditWorkspace workspace, CancellationToken ct)
    {
        string root = _storage!.Root;
        var paths = workspace.Assets.Select(a => a.Path).Append(workspace.Project.ThumbPath).ToHashSet(ProjectAssetFile.PathComparer);
        var copied = new List<string>();
        try
        {
            foreach (var (destination, source) in workspace.PendingFiles.Where(p => paths.Contains(p.Key)))
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.GetFullPath(destination);
                string directory = Path.GetDirectoryName(path)!;
                if (!ProjectAssetFile.PathComparer.Equals(directory, Path.Combine(root, "asset"))
                    && !ProjectAssetFile.PathComparer.Equals(directory, Path.Combine(root, "assets", "covers")))
                    throw new UnauthorizedAccessException("The pending file does not belong to the project asset or cover directory.");
                Directory.CreateDirectory(directory);
                await using var input = File.OpenRead(source);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                copied.Add(path);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            return copied;
        }
        catch
        {
            DeleteProjectEditFiles(copied);
            throw;
        }
    }

    private static void DeleteProjectEditFiles(IEnumerable<string> files)
    {
        foreach (string path in files)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Logger.Log(ex, $"Delete abandoned editing file {path}"); }
        }
    }
}
