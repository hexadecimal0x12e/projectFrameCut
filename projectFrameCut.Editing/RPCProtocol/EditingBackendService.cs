using projectFrameCut.Render.Contracts;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed class EditingBackendService(
    ProjectStateService state,
    AssetLibraryService assets,
    TemplateLibraryService templates,
    TextStyleLibraryService textStyles,
    bool readOnlyEndpoint,
    IEffectEditingRuntime? effectRuntime = null) : IRpcDispatcher
{
    private readonly EffectEditingService effects = new(
        effectRuntime ?? new UnavailableEffectEditingRuntime("No effect provider runtime is attached to this editing server."));

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        var operation = (EditingOperation)request.OperationCode;
        if (request.ProtocolVersion is < RenderProtocol.MinimumSupportedVersion or > RenderProtocol.CurrentVersion)
            return Error(RenderErrorCode.ProtocolMismatch, "Unsupported editing RPC version.");
        if (readOnlyEndpoint && operation is not (EditingOperation.GetRenderProjectState or EditingOperation.GetProjectHistory
            or EditingOperation.GetAssetLibraries or EditingOperation.ListTemplates or EditingOperation.GetTemplate
            or EditingOperation.ListTextStyles))
            return Error(RenderErrorCode.Unsupported, "The render endpoint allows only project state, history and library queries.");

        try
        {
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
                        return Reply(state.GetRenderState(Read<RenderProjectStateRequest>()));
                    case EditingOperation.ApplyDraftState:
                        return Reply(state.Apply(Read<ApplyDraftStateRequest>()));
                    case EditingOperation.SaveProject:
                        return Reply(await state.SaveAsync(Read<SaveEditingProjectRequest>()).ConfigureAwait(false));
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
                            AssetJson = Encode(await assets.ImportGlobalAsync(Read<ImportGlobalAssetRequest>()).ConfigureAwait(false))
                        });
                    case EditingOperation.DeleteGlobalAsset:
                        await assets.DeleteGlobalAsync(Read<DeleteGlobalAssetRequest>()).ConfigureAwait(false);
                        return Reply(new EmptyResponse());
                    case EditingOperation.ListTemplates:
                        return Reply(new TemplateCatalogResponse { ListingJson = await templates.ListAsync().ConfigureAwait(false) });
                    case EditingOperation.GetTemplate:
                        return Reply(await templates.GetPackageAsync(Read<GetTemplateRequest>().TemplateId).ConfigureAwait(false));
                    case EditingOperation.ListTextStyles:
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
                    case EditingOperation.ValidateEffectGraph:
                        return Reply(effects.ValidateGraph(Read<EffectGraphRequest>()));
                    case EditingOperation.StartProjectEditBatch:
                        return Reply(await state.StartProjectEditBatchAsync(Read<ProjectEditBatchRequest>()).ConfigureAwait(false));
                    case EditingOperation.ReadProjectEditBatch:
                        return Reply(state.ReadProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.StageProjectEditBatch:
                        return Reply(state.StageProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.CompleteProjectEditBatch:
                        return Reply(await state.CompleteProjectEditBatchAsync(Read<ProjectEditBatchRequest>(),
                            effectRuntime as IProjectEditingRuntime, cancellationToken).ConfigureAwait(false));
                    case EditingOperation.CancelProjectEditBatch:
                        return Reply(state.CancelProjectEditBatch(Read<ProjectEditBatchRequest>()));
                    case EditingOperation.ExecuteProjectEdit:
                        return Reply(await state.ExecuteProjectEditAsync(Read<ProjectEditRequest>(), effects,
                            effectRuntime as IProjectEditingRuntime, cancellationToken).ConfigureAwait(false));
                    default:
                        return Error(RenderErrorCode.Unsupported, $"Unknown editing operation {request.OperationCode}.");
                }
            }
            finally { state.Gate.Release(); }
        }
        catch (OperationCanceledException) { return Error(RenderErrorCode.Canceled, "Editing request canceled."); }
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
