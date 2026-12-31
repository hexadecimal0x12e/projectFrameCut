using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public sealed class EditingClient : IAsyncDisposable, IRpcDispatcher
{
    /// <summary>
    /// Process-wide fallback provider registered with every editing connection. The main
    /// application installs the platform provider (for example the Android SAF provider) here.
    /// </summary>
    public static IFilePayloadProvider? DefaultFilePayloadProvider { get; set; }

    private readonly IRenderTransport _transport;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly IFilePayloadProvider? _filePayloadProvider;
    private int _filePayloadRegistered;

    public EditingClient(IRenderTransport transport, string clientId, IFilePayloadProvider? filePayloadProvider = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        ClientId = string.IsNullOrWhiteSpace(clientId) ? $"client-{Guid.NewGuid():N}" : clientId;
        var provider = filePayloadProvider ?? DefaultFilePayloadProvider;
        if (transport is DirectRenderTransport direct) direct.ClientId = ClientId;
        if (provider is not null && transport is IRenderDuplexTransport duplex)
        {
            _filePayloadProvider = provider;
            var callback = new FilePayloadCallbackService(provider);
            duplex.CallbackService = duplex.CallbackService is null ? callback
                : new CompositeCallbackService(duplex.CallbackService, callback);
        }
        else
        {
            // One-way transports (for example HTTP remote sessions) cannot receive the
            // provider callback, so the capability is simply not offered there.
            if (provider is not null)
                Logger.Log("The editing transport does not support duplex callbacks; file payload capability is disabled.", "warn");
            _filePayloadProvider = null;
        }
    }

    public string ClientId { get; }
    public IFilePayloadProvider? FilePayloadProvider => _filePayloadProvider;

    /// <summary>False after the server explicitly reported that it does not support the capability.</summary>
    public bool FilePayloadCapabilityAvailable
        => _filePayloadProvider is not null && Volatile.Read(ref _filePayloadRegistered) != 2;

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken ct = default)
    {
        await EnsureFilePayloadRegisteredAsync(ct).ConfigureAwait(false);
        return await SendCoreAsync(request, ct).ConfigureAwait(false);
    }

    private async ValueTask<RenderResponseEnvelope> SendCoreAsync(RenderRequestEnvelope request, CancellationToken ct)
    {
        await _requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _transport.SendAsync(request, ct).ConfigureAwait(false);
        }
        finally { _requests.Release(); }
    }

    private async ValueTask EnsureFilePayloadRegisteredAsync(CancellationToken ct)
    {
        if (_filePayloadProvider is null || Volatile.Read(ref _filePayloadRegistered) != 0) return;
        await _requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_filePayloadProvider is null || Volatile.Read(ref _filePayloadRegistered) != 0) return;
            var request = new RenderRequestEnvelope
            {
                RequestId = Guid.NewGuid(),
                ProtocolVersion = RenderProtocol.CurrentVersion,
                ClientId = ClientId,
                Operation = (RenderOperation)EditingOperation.RegisterFilePayloadProvider,
                Payload = RenderRpcSerializer.Serialize(_filePayloadProvider.Capability),
            };
            var response = await _transport.SendAsync(request, ct).ConfigureAwait(false);
            if (response.RequestId != request.RequestId) throw new RenderPipeException("Editing RPC response request ID mismatch.");
            if (response.Error is { } error)
            {
                if (error.Code == RenderErrorCode.Unsupported) Volatile.Write(ref _filePayloadRegistered, 2);
                else throw new RenderRpcException(error);
                return;
            }
            Volatile.Write(ref _filePayloadRegistered, 1);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Log(ex, "Register file payload capability");
            throw;
        }
        finally { _requests.Release(); }
    }

    public static EditingClient Connect(EditingPipeEndpoint endpoint, string clientId, IFilePayloadProvider? filePayloadProvider = null) => new(
        endpoint.LoopbackPort is int port
            ? new UnixSocketRenderClientTransport(port, endpoint.Token, clientId)
            : endpoint.UnixSocket
            ? new UnixSocketRenderClientTransport(endpoint.PipeName, endpoint.Token, clientId)
            : new NamedPipeRenderClientTransport(endpoint.PipeName, endpoint.Token, clientId),
        clientId, filePayloadProvider);

    public ValueTask<RenderCapabilities> GetCapabilitiesAsync(CancellationToken ct = default)
        => SendAsync<RenderCapabilities>(EditingOperation.GetCapabilities, ct);
    public ValueTask<EmptyResponse> CreateAdditionalPipeAsync(string token, CancellationToken ct = default)
        => CreateAdditionalPipeAsync(token, [], ct);
    public ValueTask<EmptyResponse> CreateAdditionalPipeAsync(string token, IReadOnlyList<string> additionalSids, CancellationToken ct = default)
        => CreateAdditionalPipeAsync(token, additionalSids, EditingSessionRole.Master, string.Empty, ct);
    public ValueTask<EmptyResponse> CreateAdditionalPipeAsync(string token, IReadOnlyList<string> additionalSids,
        EditingSessionRole role, string displayName = "", CancellationToken ct = default)
        => SendAsync<CreateEditingPipeRequest, EmptyResponse>(EditingOperation.CreateAdditionalPipe,
            new() { Token = token, AdditionalSids = additionalSids.ToList(), Role = role, DisplayName = displayName }, ct);
    public ValueTask<EmptyResponse> CreateSessionPipeAsync(Guid targetSessionId, string token, IReadOnlyList<string>? additionalSids = null,
        CancellationToken ct = default)
        => SendAsync<CreateEditingPipeRequest, EmptyResponse>(EditingOperation.CreateAdditionalPipe,
            new() { Token = token, TargetSessionId = targetSessionId, AdditionalSids = additionalSids?.ToList() ?? [] }, ct);
    public ValueTask<EmptyResponse> CreateAdditionalPipeAsync(string token, bool allowUnauthorizedStaticIdPipe, CancellationToken ct = default)
        => SendAsync<CreateEditingPipeRequest, EmptyResponse>(EditingOperation.CreateAdditionalPipe,
            new() { Token = token, AllowUnauthorizedStaticIdPipe = allowUnauthorizedStaticIdPipe }, ct);
    public ValueTask<EmptyResponse> RevokeAdditionalPipeAsync(string token, CancellationToken ct = default)
        => SendAsync<CreateEditingPipeRequest, EmptyResponse>(EditingOperation.CreateAdditionalPipe, new() { Token = token, Revoke = true }, ct);
    public ValueTask<EditingSessionInfo> GetSessionInfoAsync(CancellationToken ct = default)
        => SendAsync<EditingSessionInfo>(EditingOperation.GetSessionInfo, ct);
    public ValueTask<CreateEditingSessionResponse> CreateEditingSessionAsync(CreateEditingSessionRequest request, CancellationToken ct = default)
        => SendAsync<CreateEditingSessionRequest, CreateEditingSessionResponse>(EditingOperation.CreateEditingSession, request, ct);
    public ValueTask<EditingSessionListResponse> ListEditingSessionsAsync(CancellationToken ct = default)
        => SendAsync<EditingSessionListResponse>(EditingOperation.ListEditingSessions, ct);
    public ValueTask<EmptyResponse> RevokeEditingSessionAsync(RevokeEditingSessionRequest request, CancellationToken ct = default)
        => SendAsync<RevokeEditingSessionRequest, EmptyResponse>(EditingOperation.RevokeEditingSession, request, ct);
    public ValueTask<ClipLockMutationResponse> AcquireClipLocksAsync(AcquireClipLocksRequest request, CancellationToken ct = default)
        => SendAsync<AcquireClipLocksRequest, ClipLockMutationResponse>(EditingOperation.AcquireClipLocks, request, ct);
    public ValueTask<ClipLockMutationResponse> ReleaseClipLocksAsync(ReleaseClipLocksRequest request, CancellationToken ct = default)
        => SendAsync<ReleaseClipLocksRequest, ClipLockMutationResponse>(EditingOperation.ReleaseClipLocks, request, ct);
    public ValueTask<ClipLockListResponse> GetClipLocksAsync(CancellationToken ct = default)
        => SendAsync<ClipLockListResponse>(EditingOperation.GetClipLocks, ct);
    public ValueTask<EmptyResponse> CheckClipLocksAsync(CheckClipLocksRequest request, CancellationToken ct = default)
        => SendAsync<CheckClipLocksRequest, EmptyResponse>(EditingOperation.CheckClipLocks, request, ct);
    public ValueTask<SlaveProfileStateResponse> AcquireShadowEditAsync(AcquireShadowEditRequest request, CancellationToken ct = default)
        => SendAsync<AcquireShadowEditRequest, SlaveProfileStateResponse>(EditingOperation.AcquireShadowEdit, request, ct);
    public ValueTask<EditingProjectState> SyncSlaveProfileAsync(SyncSlaveProfileRequest request, CancellationToken ct = default)
        => SendAsync<SyncSlaveProfileRequest, EditingProjectState>(EditingOperation.SyncSlaveProfile, request, ct);
    public ValueTask<OpenEditingProjectResponse> OpenProjectAsync(OpenEditingProjectRequest request, CancellationToken ct = default)
        => SendAsync<OpenEditingProjectRequest, OpenEditingProjectResponse>(EditingOperation.OpenProject, request, ct);
    public ValueTask<EmptyResponse> CloseProjectAsync(CancellationToken ct = default)
        => SendAsync<EmptyResponse>(EditingOperation.CloseProject, ct);
    public ValueTask<EmptyResponse> CancelPendingSaveAsync(CancellationToken ct = default)
        => SendAsync<EmptyResponse>(EditingOperation.CancelPendingSave, ct);
    public ValueTask<EditingRevision> GetRevisionAsync(CancellationToken ct = default)
        => SendAsync<EditingRevision>(EditingOperation.GetRevision, ct);
    public ValueTask<EditingProjectState> GetProjectStateAsync(CancellationToken ct = default)
        => SendAsync<EditingProjectState>(EditingOperation.GetProjectState, ct);
    public ValueTask<ProjectMaintenanceResponse> MaintainProjectAsync(ProjectMaintenanceRequest request, CancellationToken ct = default)
        => SendAsync<ProjectMaintenanceRequest, ProjectMaintenanceResponse>(EditingOperation.ProjectMaintenance, request, ct);

    public Task ApplyUploadedProjectFileAsync(Stream input, string fileName, Func<Guid, CancellationToken, Task> apply, CancellationToken ct)
        => ApplyUploadedProjectFileAsync(input, fileName, apply, ct, null);

    public async Task ApplyUploadedProjectFileAsync(Stream input, string fileName, Func<Guid, CancellationToken, Task> apply,
        CancellationToken ct, IProgress<AssetTransferProgress>? progress)
    {
        long length = input.Length;
        progress?.Report(new(0, length));
        var upload = await MaintainProjectAsync(new()
        {
            Operation = ProjectMaintenanceOperation.BeginUpload, Path = fileName, Length = length
        }, ct).ConfigureAwait(false);
        try
        {
            var buffer = new byte[AssetLibraryRequest.ChunkBytes];
            long offset = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await MaintainProjectAsync(new()
                {
                    Operation = ProjectMaintenanceOperation.AppendUpload, Id = upload.Id, Offset = offset,
                    Content = count == buffer.Length ? buffer : buffer[..count]
                }, ct).ConfigureAwait(false);
                offset += count;
                progress?.Report(new(offset, length));
            }
            progress?.Report(new(offset, length, IsFinalizing: true));
            ct.ThrowIfCancellationRequested();
            await apply(upload.Id, ct).ConfigureAwait(false);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await MaintainProjectAsync(new() { Operation = ProjectMaintenanceOperation.CancelUpload, Id = upload.Id }, cleanup.Token).ConfigureAwait(false); }
            catch (Exception ex) { projectFrameCut.Shared.Logger.Log(ex, "Cancel project file upload"); }
            throw;
        }
    }
    public ValueTask<EditingRevision> ApplyDraftStateAsync(ApplyDraftStateRequest request, CancellationToken ct = default)
        => SendAsync<ApplyDraftStateRequest, EditingRevision>(EditingOperation.ApplyDraftState, request, ct);
    public ValueTask<EditingRevision> SaveProjectAsync(SaveEditingProjectRequest request, CancellationToken ct = default)
        => SendAsync<SaveEditingProjectRequest, EditingRevision>(EditingOperation.SaveProject, request, ct);
    public ValueTask<RenderProjectStateResponse> GetRenderProjectStateAsync(RenderProjectStateRequest request, CancellationToken ct = default)
        => SendAsync<RenderProjectStateRequest, RenderProjectStateResponse>(EditingOperation.GetRenderProjectState, request, ct);
    public ValueTask<ProjectHistory> GetProjectHistoryAsync(CancellationToken ct = default)
        => SendAsync<ProjectHistory>(EditingOperation.GetProjectHistory, ct);
    public ValueTask<HistoryGraphResponse> GetHistoryGraphAsync(CancellationToken ct = default)
        => SendAsync<HistoryGraphResponse>(EditingOperation.GetHistoryGraph, ct);
    public ValueTask<EditingRevision> UndoAsync(CancellationToken ct = default)
        => SnapshotAsync(EditingOperation.Undo, Guid.Empty, ct);
    public ValueTask<EditingRevision> RedoAsync(CancellationToken ct = default)
        => SnapshotAsync(EditingOperation.Redo, Guid.Empty, ct);
    public ValueTask<EditingRevision> RestoreSnapshotAsync(Guid id, CancellationToken ct = default)
        => SnapshotAsync(EditingOperation.RestoreSnapshot, id, ct);
    public ValueTask<HistoryMigrationStatus> StartHistoryMigrationAsync(CancellationToken ct = default)
        => SendAsync<HistoryMigrationStatus>(EditingOperation.StartHistoryMigration, ct);
    public ValueTask<HistoryMigrationStatus> GetHistoryMigrationStatusAsync(CancellationToken ct = default)
        => SendAsync<HistoryMigrationStatus>(EditingOperation.GetHistoryMigrationStatus, ct);
    public ValueTask<HistoryMigrationStatus> CancelHistoryMigrationAsync(CancellationToken ct = default)
        => SendAsync<HistoryMigrationStatus>(EditingOperation.CancelHistoryMigration, ct);
    public ValueTask<EmptyResponse> ConfigureHistoryCacheAsync(int capacity, CancellationToken ct = default)
        => SendAsync<ConfigureHistoryCacheRequest, EmptyResponse>(EditingOperation.ConfigureHistoryCache, new() { Capacity = capacity }, ct);
    public ValueTask<EditingProjectState> BeginBatchAsync(Guid id, CancellationToken ct = default)
        => SendAsync<EditingSnapshotRequest, EditingProjectState>(EditingOperation.BeginBatch, new() { SnapshotId = id }, ct);
    public ValueTask<EmptyResponse> PrepareBatchAsync(Guid snapshotId, string settingsJson, CancellationToken ct = default)
        => SendAsync<EditingSnapshotRequest, EmptyResponse>(EditingOperation.PrepareBatch, new() { SnapshotId = snapshotId, ProjectSettingsJson = settingsJson }, ct);
    public ValueTask<EditingRevision> CommitBatchAsync(ApplyDraftStateRequest request, CancellationToken ct = default)
        => SendAsync<ApplyDraftStateRequest, EditingRevision>(EditingOperation.CommitBatch, request, ct);
    public ValueTask<EditingRevision> RollbackBatchAsync(Guid id, CancellationToken ct = default)
        => SnapshotAsync(EditingOperation.RollbackBatch, id, ct);
    public ValueTask<EditingRevision> FinalizeBatchAsync(Guid id, CancellationToken ct = default)
        => SnapshotAsync(EditingOperation.FinalizeBatch, id, ct);
    public ValueTask<AssetLibrariesResponse> GetAssetLibrariesAsync(CancellationToken ct = default)
        => SendAsync<AssetLibrariesResponse>(EditingOperation.GetAssetLibraries, ct);
    public ValueTask<FilePayloadCapabilityInfo> GetFilePayloadCapabilityAsync(CancellationToken ct = default)
        => SendAsync<FilePayloadCapabilityInfo>(EditingOperation.GetFilePayloadCapability, ct);
    public ValueTask<EmptyResponse> RegisterFilePayloadProviderAsync(FilePayloadCapabilityInfo capability, CancellationToken ct = default)
        => SendAsync<FilePayloadCapabilityInfo, EmptyResponse>(EditingOperation.RegisterFilePayloadProvider, capability, ct);
    public ValueTask<FilePayloadPickResponse> PickFilePayloadsAsync(FilePayloadPickRequest request, CancellationToken ct = default)
        => SendAsync<FilePayloadPickRequest, FilePayloadPickResponse>(EditingOperation.PickFilePayloads, request, ct);
    /// <summary>Converts drop sources using the local provider (the paths/URIs belong to this process).</summary>
    public ValueTask<FilePayloadImportResponse> ImportLocalFilePayloadsAsync(FilePayloadImportRequest request, CancellationToken ct = default)
        => _filePayloadProvider is { } provider
            ? provider.ImportAsync(request, ct)
            : ValueTask.FromException<FilePayloadImportResponse>(new FilePayloadUnavailableException());
    public ValueTask<FilePayloadImportResponse> ImportFilePayloadsAsync(FilePayloadImportRequest request, CancellationToken ct = default)
        => SendAsync<FilePayloadImportRequest, FilePayloadImportResponse>(EditingOperation.ImportFilePayloads, request, ct);
    public ValueTask<FilePayloadStatResponse> StatFilePayloadAsync(string id, CancellationToken ct = default)
        => SendAsync<FilePayloadStatRequest, FilePayloadStatResponse>(EditingOperation.StatFilePayload, new() { Id = id }, ct);
    public ValueTask<FilePayloadReadResponse> ReadFilePayloadAsync(FilePayloadReadRequest request, CancellationToken ct = default)
        => SendAsync<FilePayloadReadRequest, FilePayloadReadResponse>(EditingOperation.ReadFilePayload, request, ct);
    public async ValueTask ReleaseFilePayloadAsync(string id, CancellationToken ct = default)
        => _ = await SendAsync<FilePayloadReleaseRequest, EmptyResponse>(EditingOperation.ReleaseFilePayload, new() { Id = id }, ct).ConfigureAwait(false);
    public ValueTask<AssetLibraryResponse> ManageAssetsAsync(AssetLibraryRequest request, CancellationToken ct = default)
        => SendAsync<AssetLibraryRequest, AssetLibraryResponse>(EditingOperation.ManageAssets, request, ct);

    public ValueTask<ProjectResourceResponse> SendResourceAsync(ProjectResourceRequest request, CancellationToken ct = default)
        => SendAsync<ProjectResourceRequest, ProjectResourceResponse>(EditingOperation.ProjectResources, request, ct);

    public Task<AssetLibraryResponse> UploadAssetAsync(string path, AssetLibraryRequest request, CancellationToken ct = default)
        => UploadAssetAsync(path, request, ct, null);

    public async Task<AssetLibraryResponse> UploadAssetAsync(string path, AssetLibraryRequest request, CancellationToken ct,
        IProgress<AssetTransferProgress>? progress)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        long length = file.Length;
        progress?.Report(new(0, length));
        var upload = await ManageAssetsAsync(new()
        {
            Operation = AssetLibraryOperation.BeginUpload, Project = request.Project,
            Name = Path.GetFileName(path), Length = length
        }, ct).ConfigureAwait(false);
        try
        {
            var buffer = new byte[AssetLibraryRequest.ChunkBytes];
            long offset = 0;
            int count;
            while ((count = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await ManageAssetsAsync(new()
                {
                    Operation = AssetLibraryOperation.AppendUpload, Project = request.Project, UploadId = upload.UploadId,
                    Offset = offset, Content = count == buffer.Length ? buffer : buffer[..count]
                }, ct).ConfigureAwait(false);
                offset += count;
                progress?.Report(new(offset, length));
            }
            progress?.Report(new(offset, length, IsFinalizing: true));
            request.Operation = AssetLibraryOperation.Import;
            request.UploadId = upload.UploadId;
            request.SourcePath = "";
            return await ManageAssetsAsync(request, ct).ConfigureAwait(false);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await ManageAssetsAsync(new()
                {
                    Operation = AssetLibraryOperation.CancelUpload, Project = request.Project, UploadId = upload.UploadId
                }, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { projectFrameCut.Shared.Logger.Log(ex, "Cancel asset upload"); }
            throw;
        }
    }
    public ValueTask<AssetEntryResponse> ImportGlobalAssetAsync(ImportGlobalAssetRequest request, CancellationToken ct = default)
        => SendAsync<ImportGlobalAssetRequest, AssetEntryResponse>(EditingOperation.ImportGlobalAsset, request, ct);
    public ValueTask<EmptyResponse> DeleteGlobalAssetAsync(DeleteGlobalAssetRequest request, CancellationToken ct = default)
        => SendAsync<DeleteGlobalAssetRequest, EmptyResponse>(EditingOperation.DeleteGlobalAsset, request, ct);
    public ValueTask<TemplateCatalogResponse> ListTemplatesAsync(CancellationToken ct = default)
        => SendAsync<TemplateCatalogResponse>(EditingOperation.ListTemplates, ct);
    public ValueTask<TemplatePackageResponse> GetTemplateAsync(GetTemplateRequest request, CancellationToken ct = default)
        => SendAsync<GetTemplateRequest, TemplatePackageResponse>(EditingOperation.GetTemplate, request, ct);
    public ValueTask<TextStyleCatalogResponse> ListTextStylesAsync(CancellationToken ct = default)
        => SendAsync<TextStyleCatalogResponse>(EditingOperation.ListTextStyles, ct);
    public ValueTask<EmptyResponse> SaveTextStyleAsync(SaveTextStyleRequest request, CancellationToken ct = default)
        => SendAsync<SaveTextStyleRequest, EmptyResponse>(EditingOperation.SaveTextStyle, request, ct);
    public ValueTask<EmptyResponse> DeleteTextStyleAsync(DeleteTextStyleRequest request, CancellationToken ct = default)
        => SendAsync<DeleteTextStyleRequest, EmptyResponse>(EditingOperation.DeleteTextStyle, request, ct);
    public ValueTask<EmptyResponse> ImportTextStyleAsync(ImportTextStyleRequest request, CancellationToken ct = default)
        => SendAsync<ImportTextStyleRequest, EmptyResponse>(EditingOperation.ImportTextStyle, request, ct);
    public ValueTask<EffectPanelResponse> GetClipEffectPanelAsync(EffectPanelRequest request, CancellationToken ct = default)
        => SendAsync<EffectPanelRequest, EffectPanelResponse>(EditingOperation.GetClipEffectPanel, request, ct);
    public ValueTask<EffectPanelResponse> ApplyClipEffectEditAsync(EffectPanelRequest request, CancellationToken ct = default)
        => SendAsync<EffectPanelRequest, EffectPanelResponse>(EditingOperation.ApplyClipEffectEdit, request, ct);
    public ValueTask<EffectStageCopyResponse> CopyClipEffectStageAsync(EffectStageCopyRequest request, CancellationToken ct = default)
        => SendAsync<EffectStageCopyRequest, EffectStageCopyResponse>(EditingOperation.CopyClipEffectStage, request, ct);

    public ValueTask<ProjectEditResponse> ExecuteProjectEditAsync(ProjectEditRequest request, CancellationToken ct = default)
        => SendAsync<ProjectEditRequest, ProjectEditResponse>(EditingOperation.ExecuteProjectEdit, request, ct);

    public ValueTask<EffectGraphResponse> ValidateEffectGraphAsync(EffectGraphRequest request, CancellationToken ct = default)
        => SendAsync<EffectGraphRequest, EffectGraphResponse>(EditingOperation.ValidateEffectGraph, request, ct);

    public ValueTask<ProjectEditResponse> StartProjectEditBatchAsync(ProjectEditBatchRequest request, CancellationToken ct = default)
        => SendBatchAsync(EditingOperation.StartProjectEditBatch, request, ct);

    public ValueTask<ProjectEditResponse> ReadProjectEditBatchAsync(ProjectEditBatchRequest request, CancellationToken ct = default)
        => SendBatchAsync(EditingOperation.ReadProjectEditBatch, request, ct);

    public ValueTask<ProjectEditResponse> StageProjectEditBatchAsync(ProjectEditBatchRequest request, CancellationToken ct = default)
        => SendBatchAsync(EditingOperation.StageProjectEditBatch, request, ct);

    public ValueTask<ProjectEditResponse> CompleteProjectEditBatchAsync(ProjectEditBatchRequest request, CancellationToken ct = default)
        => SendBatchAsync(EditingOperation.CompleteProjectEditBatch, request, ct);

    public ValueTask<ProjectEditResponse> CancelProjectEditBatchAsync(ProjectEditBatchRequest request, CancellationToken ct = default)
        => SendBatchAsync(EditingOperation.CancelProjectEditBatch, request, ct);

    private ValueTask<ProjectEditResponse> SendBatchAsync(EditingOperation operation, ProjectEditBatchRequest request, CancellationToken ct)
        => SendAsync<ProjectEditBatchRequest, ProjectEditResponse>(operation, request, ct);

    private ValueTask<EditingRevision> SnapshotAsync(EditingOperation operation, Guid id, CancellationToken ct)
        => SendAsync<EditingSnapshotRequest, EditingRevision>(operation, new() { SnapshotId = id }, ct);

    private ValueTask<T> SendAsync<T>(EditingOperation operation, CancellationToken ct)
        => SendAsync<EmptyRequest, T>(operation, new(), ct);

    private async ValueTask<TResponse> SendAsync<TRequest, TResponse>(EditingOperation operation, TRequest payload, CancellationToken ct)
    {
        var requestId = Guid.NewGuid();
        var response = await DispatchAsync(new()
        {
            RequestId = requestId, ProtocolVersion = RenderProtocol.CurrentVersion, ClientId = ClientId,
            OperationCode = (int)operation, Payload = RenderRpcSerializer.Serialize(payload)
        }, ct).ConfigureAwait(false);
        if (response.RequestId == Guid.Empty && response.Error is { Code: RenderErrorCode.Unauthorized } unauthorized)
            throw new RenderRpcException(unauthorized);
        if (response.RequestId != requestId) throw new RenderPipeException("Editing RPC response request ID mismatch.");
        if (response.Error is { } error) throw new RenderRpcException(error);
        return RenderRpcSerializer.Deserialize<TResponse>(response.Payload);
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

    private sealed class CompositeCallbackService(IRenderService first, IRenderService second) : IRenderService
    {
        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            var response = await first.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.Error?.Code != RenderErrorCode.Unsupported) return response;
            return await second.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
