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
    public Func<string, bool, IReadOnlyList<string>, CancellationToken, Task>? ManageAdditionalPipe { get; set; }
    private readonly FilePayloadProviderRegistry _filePayloads = filePayloads ?? new();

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
            or EditingOperation.ReadFilePayload or EditingOperation.ReleaseFilePayload))
            return Error(RenderErrorCode.Unsupported, "The render endpoint allows only project state, history and library queries.");

        try
        {
            if (operation == EditingOperation.CreateAdditionalPipe)
            {
                var pipeRequest = Read<CreateEditingPipeRequest>();
                var token = pipeRequest.Token;
                if (token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new ArgumentException("Pipe token must contain 64 hexadecimal characters.");
                if (ManageAdditionalPipe is null) return Error(RenderErrorCode.Unsupported, "Additional editing pipes are unavailable.");
                await ManageAdditionalPipe(token, pipeRequest.Revoke, pipeRequest.AdditionalSids, cancellationToken).ConfigureAwait(false);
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
                    return Reply(await resources.HandleAsync(Read<ProjectResourceRequest>(), cancellationToken).ConfigureAwait(false));
            }
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (state.HasProjectEditBatch && operation is EditingOperation.ApplyDraftState or EditingOperation.SaveProject
                    or EditingOperation.Undo or EditingOperation.Redo or EditingOperation.RestoreSnapshot or EditingOperation.DeleteSnapshot
                    or EditingOperation.BeginBatch or EditingOperation.PrepareBatch or EditingOperation.CommitBatch
                    or EditingOperation.FinalizeBatch or EditingOperation.RollbackBatch)
                    throw new InvalidOperationException("A project batch is active.");
                switch (operation)
                {
                    case EditingOperation.GetCapabilities:
                        return Reply(new RenderCapabilities
                        {
                            ProtocolVersion = RenderProtocol.CurrentVersion,
                            MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
                            Operations = Enum.GetNames<EditingOperation>().ToList()
                        });
                    case EditingOperation.OpenProject:
                        return Reply(await state.OpenAsync(Read<OpenEditingProjectRequest>()).ConfigureAwait(false));
                    case EditingOperation.CloseProject:
                        state.Close();
                        return Reply(new EmptyResponse());
                    case EditingOperation.CancelPendingSave:
                        state.CancelPendingSave();
                        return Reply(new EmptyResponse());
                    case EditingOperation.GetRevision:
                        return Reply(state.GetRevision());
                    case EditingOperation.GetProjectState:
                        return Reply(state.GetState());
                    case EditingOperation.GetRenderProjectState:
                        return Reply(state.GetRenderState(Read<RenderProjectStateRequest>(), cancellationToken));
                    case EditingOperation.ApplyDraftState:
                    {
                        var draft = Read<ApplyDraftStateRequest>();
                        state.ResolveAssetState(draft);
                        return Reply(state.Apply(draft));
                    }
                    case EditingOperation.SaveProject:
                    {
                        var save = Read<SaveEditingProjectRequest>();
                        state.ResolveAssetState(save.State);
                        return Reply(await state.SaveAsync(save).ConfigureAwait(false));
                    }
                    case EditingOperation.GetProjectHistory:
                        return Reply(state.GetHistory().History);
                    case EditingOperation.GetHistoryGraph:
                        return Reply(state.GetHistory());
                    case EditingOperation.Undo:
                    case EditingOperation.Redo:
                    case EditingOperation.RestoreSnapshot:
                        return Reply(await state.NavigateAsync(operation, Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.DeleteSnapshot:
                        return Reply(await state.DeleteSnapshotsAsync(Read<EditingSnapshotRequest>()).ConfigureAwait(false));
                    case EditingOperation.BeginBatch:
                        return Reply(await state.BeginBatchAsync(Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.PrepareBatch:
                        await state.PrepareBatchAsync(Read<EditingSnapshotRequest>()).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.CommitBatch:
                        return Reply(await state.CommitBatchAsync(Read<ApplyDraftStateRequest>()).ConfigureAwait(false));
                    case EditingOperation.RollbackBatch:
                        return Reply(await state.RollbackBatchAsync(Read<EditingSnapshotRequest>().SnapshotId).ConfigureAwait(false));
                    case EditingOperation.FinalizeBatch:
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
                        return Reply(state.HandleEffectPanel(Read<EffectPanelRequest>(), effects, edit: false));
                    case EditingOperation.ApplyClipEffectEdit:
                        return Reply(state.HandleEffectPanel(Read<EffectPanelRequest>(), effects, edit: true));
                    case EditingOperation.CopyClipEffectStage:
                        return Reply(state.HandleEffectStageCopy(Read<EffectStageCopyRequest>(), effects));
                    case EditingOperation.ValidateEffectGraph:
                        return Reply(effects.ValidateGraph(Read<EffectGraphRequest>()));
                    case EditingOperation.StartProjectEditBatch:
                    {
                        var batch = Read<ProjectEditBatchRequest>();
                        state.ResolveAssetState(batch.Draft);
                        return Reply(await state.StartProjectEditBatchAsync(batch).ConfigureAwait(false));
                    }
                    case EditingOperation.ReadProjectEditBatch:
                        return Reply(state.ReadProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.StageProjectEditBatch:
                    {
                        var batch = Read<ProjectEditBatchRequest>();
                        state.ResolveAssetState(batch.Draft);
                        return Reply(state.StageProjectEditBatch(batch));
                    }
                    case EditingOperation.CompleteProjectEditBatch:
                        return Reply(await state.CompleteProjectEditBatchAsync(Read<ProjectEditBatchRequest>(),
                            effectRuntime as IProjectEditingRuntime, cancellationToken).ConfigureAwait(false));
                    case EditingOperation.CancelProjectEditBatch:
                        return Reply(state.CancelProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.ExecuteProjectEdit:
                        return Reply(await state.ExecuteProjectEditWithUploadAsync(Read<ProjectEditRequest>(), effects,
                            effectRuntime as IProjectEditingRuntime, request.ClientId, cancellationToken).ConfigureAwait(false));
                    case EditingOperation.ProjectMaintenance:
                        return Reply(await state.MaintainAsync(Read<ProjectMaintenanceRequest>(), request.ClientId, cancellationToken).ConfigureAwait(false));
                    default:
                        return Error(RenderErrorCode.Unsupported, $"Unknown editing operation {request.OperationCode}.");
                }
            }
            finally { state.Gate.Release(); }
        }
        catch (OperationCanceledException) { return Error(RenderErrorCode.Canceled, "Editing request canceled."); }
        catch (ProjectInUseException ex) { return Error(RenderErrorCode.ProjectInUse, ex.Message); }
        catch (RenderRpcException ex) { return Error(ex.Error.Code, ex.Error.Message); }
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
