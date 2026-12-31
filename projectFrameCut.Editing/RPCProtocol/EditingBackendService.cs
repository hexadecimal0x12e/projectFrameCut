using projectFrameCut.Render.Contracts;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed class EditingBackendService(
    ProjectStateService state,
    AssetLibraryService assets,
    TemplateLibraryService templates,
    TextStyleLibraryService textStyles,
    ProjectResourceService resources,
    bool readOnlyEndpoint,
    IEffectEditingRuntime? effectRuntime = null,
    FilePayloadProviderRegistry? filePayloads = null) : IRpcDispatcher, IRpcCallbackConnectionHost
{
    public Func<string, bool, IReadOnlyList<string>, EditingSessionRegistry.SessionRecord?, bool, CancellationToken, Task>? ManageAdditionalPipe { get; set; }
    private readonly FilePayloadProviderRegistry _filePayloads = filePayloads ?? new();

    internal EditingSessionRegistry Sessions => state.Sessions;

    internal void ScheduleDisconnectGraceRollback(Guid sessionId, CancellationTokenSource cts)
    {
        var grace = state.DisconnectLockGracePeriod;
        _ = Task.Run(async () =>
        {
            try
            {
                if (grace > TimeSpan.Zero)
                    await Task.Delay(grace, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;
                await state.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (cts.IsCancellationRequested) return;
                    var session = Sessions.TryGet(sessionId);
                    if (session is null || session.ActiveConnections > 0) return;
                    if (state.RollbackAndReleaseSessionLocks(sessionId))
                        Logger.Log($"Rolled back uncommitted clip locks for disconnected session {sessionId} ({session.DisplayName}).", "warn");
                }
                finally { state.Gate.Release(); }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { Logger.Log(ex, $"Disconnect grace rollback for session {sessionId}"); }
            finally { Sessions.ClearGraceTimer(sessionId, cts); }
        });
    }

    IDisposable IRpcCallbackConnectionHost.Connect(string clientId,
        Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback)
        => _filePayloads.Connect(clientId, callback);

    private readonly EffectEditingService effects = new(
        effectRuntime ?? new UnavailableEffectEditingRuntime("No effect provider runtime is attached to this editing server."));

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        var operation = (EditingOperation)request.OperationCode;
        if (request.ProtocolVersion is < RenderProtocol.MinimumSupportedVersion or > RenderProtocol.CurrentVersion)
            return Error(RenderErrorCode.ProtocolMismatch, "Unsupported editing RPC version.");
        if (readOnlyEndpoint && operation is not (EditingOperation.GetRenderProjectState or EditingOperation.GetProjectHistory
            or EditingOperation.GetAssetLibraries or EditingOperation.ListTemplates or EditingOperation.GetTemplate
            or EditingOperation.ListTextStyles or EditingOperation.GetFilePayloadCapability or EditingOperation.StatFilePayload
            or EditingOperation.ReadFilePayload or EditingOperation.ReleaseFilePayload
            or EditingOperation.ProjectResources))
            return Error(RenderErrorCode.Unsupported, "The render endpoint allows only project state, history and library queries.");

        try
        {
            var authenticated = Sessions.ResolveAuthenticated(request);
            if (operation == EditingOperation.CreateAdditionalPipe)
            {
                var pipeRequest = Read<CreateEditingPipeRequest>();
                var token = pipeRequest.Token;
                if (token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new ArgumentException("Pipe token must contain 64 hexadecimal characters.");
                if (pipeRequest.Revoke)
                {
                    if (ManageAdditionalPipe is null) return Error(RenderErrorCode.Unsupported, "Additional editing pipes are unavailable.");
                    var revoked = Sessions.RevokePipeToken(authenticated, token);
                    await ManageAdditionalPipe(token, true, pipeRequest.AdditionalSids, null, false, cancellationToken).ConfigureAwait(false);
                    if (revoked is not null)
                    {
                        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try { state.RollbackAndReleaseSessionLocks(revoked.SessionId); }
                        finally { state.Gate.Release(); }
                    }
                    return Reply(new EmptyResponse());
                }
                if (!authenticated.Role.IsMasterOrOwner())
                    throw new UnauthorizedAccessException("Only an Owner or Master session can create additional pipes.");
                if (ManageAdditionalPipe is null) return Error(RenderErrorCode.Unsupported, "Additional editing pipes are unavailable.");
                EditingSessionRegistry.SessionRecord pipeSession;
                if (pipeRequest.TargetSessionId != Guid.Empty)
                {
                    pipeSession = Sessions.BindPipeToken(authenticated, pipeRequest.TargetSessionId, token);
                }
                else
                {
                    var parent = pipeRequest.ParentSessionId != Guid.Empty
                        ? Sessions.ResolveEffectiveCaller(authenticated, pipeRequest.ParentSessionId)
                        : authenticated;
                    pipeSession = Sessions.CreateSession(parent, pipeRequest.Role, pipeRequest.DisplayName, token, bindPipeToken: true, userId: pipeRequest.UserId);
                }
                await ManageAdditionalPipe(token, false, pipeRequest.AdditionalSids, pipeSession, pipeRequest.AllowUnauthorizedStaticIdPipe, cancellationToken).ConfigureAwait(false);
                return Reply(new EmptyResponse());
            }
            var assetRequest = operation == EditingOperation.ManageAssets ? Read<AssetLibraryRequest>() : null;
            if (assetRequest is { Operation: AssetLibraryOperation.BuildTimelineThumbnails, Project: false } thumbnails)
            {
                await assets.BuildTimelineThumbnailsAsync(thumbnails.AssetId, cancellationToken).ConfigureAwait(false);
                return Reply(new AssetLibraryResponse());
            }
            // File payload capability operations never touch project state. In particular,
            // PickFilePayloads waits for a user interaction and must not hold the state gate.
            switch (operation)
            {
                case EditingOperation.GetFilePayloadCapability:
                    return Reply(_filePayloads.GetCapability(request.ClientId) ?? new FilePayloadCapabilityInfo());
                case EditingOperation.RegisterFilePayloadProvider:
                    _ = _filePayloads.Register(request.ClientId, Read<FilePayloadCapabilityInfo>());
                    return Reply(new EmptyResponse());
                case EditingOperation.PickFilePayloads:
                    return Reply(await _filePayloads.PickAsync(Read<FilePayloadPickRequest>(), request.ClientId, cancellationToken).ConfigureAwait(false));
                case EditingOperation.ImportFilePayloads:
                    return Reply(await _filePayloads.ImportAsync(Read<FilePayloadImportRequest>(), request.ClientId, cancellationToken).ConfigureAwait(false));
                case EditingOperation.StatFilePayload:
                    return Reply(new FilePayloadStatResponse
                    {
                        File = await _filePayloads.StatAsync(Read<FilePayloadStatRequest>().Id, request.ClientId, cancellationToken).ConfigureAwait(false)
                    });
                case EditingOperation.ReadFilePayload:
                    return Reply(await _filePayloads.ReadAsync(Read<FilePayloadReadRequest>(), request.ClientId, cancellationToken).ConfigureAwait(false));
                case EditingOperation.ReleaseFilePayload:
                    await _filePayloads.ReleaseAsync(Read<FilePayloadReleaseRequest>().Id, request.ClientId, cancellationToken).ConfigureAwait(false);
                    return Reply(new EmptyResponse());
                case EditingOperation.ProjectResources:
                {
                    var resourceRequest = Read<ProjectResourceRequest>();
                    if (readOnlyEndpoint && resourceRequest.Operation is not (ProjectResourceOperation.ListLibraries
                        or ProjectResourceOperation.Query or ProjectResourceOperation.Get
                        or ProjectResourceOperation.ReadPackage or ProjectResourceOperation.GetPreview))
                        return Error(RenderErrorCode.Unsupported, "The render endpoint allows only read-only resource queries.");
                    bool isProjectWrite = string.Equals(resourceRequest.Scope, "project", StringComparison.OrdinalIgnoreCase)
                        && resourceRequest.Operation is ProjectResourceOperation.Mutate or ProjectResourceOperation.CommitUpload
                            or ProjectResourceOperation.SetPreview or ProjectResourceOperation.RegisterDirectory or ProjectResourceOperation.Scan;
                    if (resourceRequest.Operation == ProjectResourceOperation.CommitUpload)
                        isProjectWrite = true;
                    if (!isProjectWrite)
                        return Reply(await resources.HandleAsync(resourceRequest, cancellationToken).ConfigureAwait(false));
                    await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (state.IsHistoryMigrationRunning)
                            throw new InvalidOperationException("Project history migration is currently running.");
                        return Reply(await resources.HandleAsync(resourceRequest, cancellationToken).ConfigureAwait(false));
                    }
                    finally { state.Gate.Release(); }
                }
            }
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (state.HasProjectEditBatch && operation is EditingOperation.ApplyDraftState or EditingOperation.SaveProject
                    or EditingOperation.Undo or EditingOperation.Redo or EditingOperation.RestoreSnapshot
                    or EditingOperation.BeginBatch or EditingOperation.PrepareBatch or EditingOperation.CommitBatch
                    or EditingOperation.FinalizeBatch or EditingOperation.RollbackBatch)
                    throw new InvalidOperationException("A project batch is active.");
                if (state.IsHistoryMigrationRunning && operation is not (EditingOperation.GetCapabilities or EditingOperation.GetSessionInfo
                    or EditingOperation.GetHistoryMigrationStatus or EditingOperation.CancelHistoryMigration or EditingOperation.CloseProject
                    or EditingOperation.GetRevision or EditingOperation.GetProjectState or EditingOperation.GetProjectHistory
                    or EditingOperation.GetHistoryGraph))
                    throw new InvalidOperationException("Project history migration is currently running.");
                switch (operation)
                {
                    case EditingOperation.GetCapabilities:
                        return Reply(new RenderCapabilities
                        {
                            ProtocolVersion = RenderProtocol.CurrentVersion,
                            MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
                            Operations = Enum.GetNames<EditingOperation>().ToList()
                        });
                    case EditingOperation.GetSessionInfo:
                        return Reply(authenticated.ToInfo(
                            state.ClipLocks.HeldBy(authenticated.SessionId),
                            state.ClipLocks.HasDirtyHeldBy(authenticated.SessionId),
                            state.IsShadowEditEnabled(authenticated.SessionId)));
                    case EditingOperation.CreateEditingSession:
                    {
                        var createReq = Read<CreateEditingSessionRequest>();
                        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                        var created = Sessions.CreateSession(authenticated, createReq.Role, createReq.DisplayName, token,
                            bindPipeToken: createReq.CreatePipe, transportKind: createReq.TransportKind, userId: createReq.UserId);
                        var pipeName = string.Empty;
                        if (createReq.CreatePipe)
                        {
                            if (ManageAdditionalPipe is null)
                                throw new NotSupportedException("Additional editing pipes are unavailable.");
                            await ManageAdditionalPipe(token, false, createReq.AdditionalSids, created, false, cancellationToken).ConfigureAwait(false);
                            pipeName = RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix;
                        }
                        return Reply(new CreateEditingSessionResponse
                        {
                            Session = created.ToInfo([]),
                            Token = token,
                            PipeName = pipeName,
                        });
                    }
                    case EditingOperation.ListEditingSessions:
                        if (authenticated.Role != EditingSessionRole.Owner)
                            throw new UnauthorizedAccessException("Only the Owner session can list editing sessions.");
                        return Reply(new EditingSessionListResponse
                        {
                            Sessions = Sessions.List(state.ClipLocks.HeldBy, state.ClipLocks.HasDirtyHeldBy, state.IsShadowEditEnabled),
                        });
                    case EditingOperation.RevokeEditingSession:
                    {
                        var revokeReq = Read<RevokeEditingSessionRequest>();
                        var revoked = Sessions.Revoke(authenticated, revokeReq.SessionId);
                        if (!string.IsNullOrEmpty(revoked.PipeToken) && ManageAdditionalPipe is not null)
                            await ManageAdditionalPipe(revoked.PipeToken, true, [], null, false, cancellationToken).ConfigureAwait(false);
                        if (revokeReq.CommitDirty)
                            await state.CommitAndReleaseSessionLocksAsync(revoked.SessionId, revokeReq.Change).ConfigureAwait(false);
                        else
                            state.RollbackAndReleaseSessionLocks(revoked.SessionId);
                        return Reply(new EmptyResponse());
                    }
                    case EditingOperation.AcquireClipLocks:
                    {
                        var lockReq = Read<AcquireClipLocksRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, lockReq.OnBehalfOfSessionId);
                        return Reply(state.AcquireClipLocks(caller, lockReq));
                    }
                    case EditingOperation.ReleaseClipLocks:
                    {
                        var unlockReq = Read<ReleaseClipLocksRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, unlockReq.OnBehalfOfSessionId);
                        return Reply(await state.ReleaseClipLocksAsync(caller, unlockReq).ConfigureAwait(false));
                    }
                    case EditingOperation.GetClipLocks:
                        return Reply(new ClipLockListResponse { Locks = state.ClipLocks.List() });
                    case EditingOperation.CheckClipLocks:
                    {
                        var checkReq = Read<CheckClipLocksRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, checkReq.OnBehalfOfSessionId);
                        state.CheckClipLocks(caller, checkReq);
                        return Reply(new EmptyResponse());
                    }
                    case EditingOperation.AcquireShadowEdit:
                    {
                        var shadowReq = Read<AcquireShadowEditRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, shadowReq.OnBehalfOfSessionId);
                        return Reply(state.AcquireShadowEdit(caller, shadowReq));
                    }
                    case EditingOperation.SyncSlaveProfile:
                    {
                        var syncReq = Read<SyncSlaveProfileRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, syncReq.OnBehalfOfSessionId);
                        return Reply(state.SyncSlaveProfile(caller, syncReq));
                    }
                    case EditingOperation.OpenProject:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can open projects.");
                        return Reply(await state.OpenAsync(Read<OpenEditingProjectRequest>()).ConfigureAwait(false));
                    case EditingOperation.CloseProject:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can close projects.");
                        state.Close();
                        return Reply(new EmptyResponse());
                    case EditingOperation.CancelPendingSave:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can cancel pending saves.");
                        state.CancelPendingSave();
                        return Reply(new EmptyResponse());
                    case EditingOperation.GetRevision:
                        return Reply(state.GetRevision(authenticated));
                    case EditingOperation.GetProjectState:
                        return Reply(state.GetState(authenticated));
                    case EditingOperation.GetRenderProjectState:
                        return Reply(state.GetRenderState(Read<RenderProjectStateRequest>(), cancellationToken, authenticated));
                    case EditingOperation.ApplyDraftState:
                    {
                        var draft = Read<ApplyDraftStateRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, draft.OnBehalfOfSessionId);
                        state.ResolveAssetState(draft);
                        return Reply(await state.ApplyAsync(draft, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.SaveProject:
                    {
                        var save = Read<SaveEditingProjectRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, save.OnBehalfOfSessionId);
                        state.ResolveAssetState(save.State);
                        return Reply(await state.SaveAsync(save, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.GetProjectHistory:
                        return Reply(state.GetHistory(authenticated).History);
                    case EditingOperation.GetHistoryGraph:
                        return Reply(state.GetHistory(authenticated));
                    case EditingOperation.Undo:
                    case EditingOperation.Redo:
                    case EditingOperation.RestoreSnapshot:
                        return Reply(await state.NavigateAsync(operation, Read<EditingSnapshotRequest>().SnapshotId, authenticated).ConfigureAwait(false));
                    case EditingOperation.StartHistoryMigration:
                        return Reply(await state.StartHistoryMigrationAsync(authenticated).ConfigureAwait(false));
                    case EditingOperation.GetHistoryMigrationStatus:
                        return Reply(state.GetHistoryMigrationStatus());
                    case EditingOperation.CancelHistoryMigration:
                        return Reply(state.CancelHistoryMigration(authenticated));
                    case EditingOperation.ConfigureHistoryCache:
                        state.ConfigureHistoryCache(Read<ConfigureHistoryCacheRequest>(), authenticated);
                        return Reply(new EmptyResponse());
                    case EditingOperation.BeginBatch:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can begin a batch.");
                        if (state.ClipLocks.HasAnyLock)
                            throw state.ClipLocks.CreateAnyLockConflictException("begin a batch");
                        return Reply(await state.BeginBatchAsync(Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.PrepareBatch:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can prepare a batch.");
                        await state.PrepareBatchAsync(Read<EditingSnapshotRequest>()).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.CommitBatch:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can commit a batch.");
                        if (state.ClipLocks.HasAnyLock)
                            throw state.ClipLocks.CreateAnyLockConflictException("commit a batch");
                        return Reply(await state.CommitBatchAsync(Read<ApplyDraftStateRequest>()).ConfigureAwait(false));
                    case EditingOperation.RollbackBatch:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can roll back a batch.");
                        return Reply(await state.RollbackBatchAsync(Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.FinalizeBatch:
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can finalize a batch.");
                        return Reply(await state.FinalizeBatchAsync(Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.GetAssetLibraries:
                        return Reply(new AssetLibrariesResponse
                        {
                            ProjectAssetsJson = Encode(state.Assets),
                            GlobalAssetsJson = assets.ReadGlobalJson(),
                            GlobalDatabasePath = assets.GlobalDatabasePath ?? ""
                        });
                    case EditingOperation.ImportGlobalAsset:
                        return Reply(new AssetEntryResponse
                        {
                            AssetJson = Encode(await assets.ImportGlobalAsync(Read<ImportGlobalAssetRequest>(), cancellationToken).ConfigureAwait(false))
                        });
                    case EditingOperation.DeleteGlobalAsset:
                        await assets.DeleteGlobalAsync(Read<DeleteGlobalAssetRequest>(), cancellationToken).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.ManageAssets:
                        return Reply(await state.ManageAssetsAsync(assetRequest!, request.ClientId, cancellationToken).ConfigureAwait(false));
                    case EditingOperation.ListTemplates:
                        await resources.EnsureGlobalLibraryAsync(cancellationToken).ConfigureAwait(false);
                        return Reply(new TemplateCatalogResponse { ListingJson = await templates.ListAsync().ConfigureAwait(false) });
                    case EditingOperation.GetTemplate:
                        return Reply(await templates.GetPackageAsync(Read<GetTemplateRequest>(), cancellationToken).ConfigureAwait(false));
                    case EditingOperation.ListTextStyles:
                        await resources.EnsureGlobalLibraryAsync(cancellationToken).ConfigureAwait(false);
                        return Reply(new TextStyleCatalogResponse { PresetJson = await textStyles.ListAsync().ConfigureAwait(false) });
                    case EditingOperation.SaveTextStyle:
                        await textStyles.SaveAsync(Read<SaveTextStyleRequest>().PresetJson).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.DeleteTextStyle:
                        await textStyles.DeleteAsync(Read<DeleteTextStyleRequest>().Id).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.ImportTextStyle:
                        await textStyles.ImportAsync(Read<ImportTextStyleRequest>().PresetJson).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.GetClipEffectPanel:
                    {
                        var panelReq = Read<EffectPanelRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, panelReq.OnBehalfOfSessionId);
                        return Reply(await state.HandleEffectPanelAsync(panelReq, effects, edit: false, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.ApplyClipEffectEdit:
                    {
                        var panelReq = Read<EffectPanelRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, panelReq.OnBehalfOfSessionId);
                        return Reply(await state.HandleEffectPanelAsync(panelReq, effects, edit: true, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.CopyClipEffectStage:
                    {
                        var copyReq = Read<EffectStageCopyRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, copyReq.OnBehalfOfSessionId);
                        return Reply(await state.HandleEffectStageCopyAsync(copyReq, effects, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.ValidateEffectGraph:
                        return Reply(effects.ValidateGraph(Read<EffectGraphRequest>()));
                    case EditingOperation.StartProjectEditBatch:
                    {
                        var batch = Read<ProjectEditBatchRequest>();
                        state.ResolveAssetState(batch.Draft);
                        return Reply(await state.StartProjectEditBatchAsync(batch, authenticated).ConfigureAwait(false));
                    }
                    case EditingOperation.ReadProjectEditBatch:
                        return Reply(state.ReadProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.StageProjectEditBatch:
                    {
                        var batch = Read<ProjectEditBatchRequest>();
                        if (!authenticated.Role.IsMasterOrOwner())
                            throw new UnauthorizedAccessException("Only an Owner or Master session can stage a project edit batch.");
                        state.ResolveAssetState(batch.Draft);
                        return Reply(state.StageProjectEditBatch(batch));
                    }
                    case EditingOperation.CompleteProjectEditBatch:
                        return Reply(await state.CompleteProjectEditBatchAsync(Read<ProjectEditBatchRequest>(),
                            effectRuntime as IProjectEditingRuntime, cancellationToken, authenticated).ConfigureAwait(false));
                    case EditingOperation.CancelProjectEditBatch:
                        return Reply(state.CancelProjectEditBatch(Read<ProjectEditBatchRequest>(), authenticated));
                    case EditingOperation.ExecuteProjectEdit:
                    {
                        var editReq = Read<ProjectEditRequest>();
                        var caller = Sessions.ResolveEffectiveCaller(authenticated, editReq.OnBehalfOfSessionId);
                        return Reply(await state.ExecuteProjectEditWithUploadAsync(editReq, effects,
                            effectRuntime as IProjectEditingRuntime, request.ClientId, cancellationToken, caller).ConfigureAwait(false));
                    }
                    case EditingOperation.ProjectMaintenance:
                        return Reply(await state.MaintainAsync(Read<ProjectMaintenanceRequest>(), request.ClientId, cancellationToken, authenticated).ConfigureAwait(false));
                    default:
                        return Error(RenderErrorCode.Unsupported, $"Unknown editing operation {request.OperationCode}.");
                }
            }
            finally { state.Gate.Release(); }
        }
        catch (OperationCanceledException) { return Error(RenderErrorCode.Canceled, "Editing request canceled."); }
        catch (ProjectInUseException ex) { return Error(RenderErrorCode.ProjectInUse, ex.Message); }
        catch (RenderRpcException ex) { return new() { RequestId = request.RequestId, Error = ex.Error }; }
        catch (UnauthorizedAccessException ex) { return Error(RenderErrorCode.Unauthorized, ex.Message, ex); }
        catch (KeyNotFoundException ex) { return Error(RenderErrorCode.SessionNotFound, ex.Message, ex); }
        catch (ArgumentException ex) { return Error(RenderErrorCode.InvalidRequest, ex.Message, ex); }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Editing RPC {operation}");
            return Error(RenderErrorCode.BackendFailure, ex.Message, ex);
        }

        T Read<T>() => RenderRpcSerializer.Deserialize<T>(request.Payload);
        RenderResponseEnvelope Reply<T>(T payload) => new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(payload) };
        RenderResponseEnvelope Error(RenderErrorCode code, string message, Exception? ex = null) => new()
        {
            RequestId = request.RequestId,
            Error = ex is null ? new RemoteError { Code = code, Message = message } : new RemoteError(ex, code)
        };
    }
}
