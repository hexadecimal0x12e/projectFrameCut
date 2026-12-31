using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.PowerShell;

/// <summary>
/// Minimal editing RPC client used by the module. The editing wire contract is compiled into this
/// module (see the linked EditingProtocol.cs); the state itself stays in the editing server.
/// </summary>
internal sealed class EditingChannel : IAsyncDisposable
{
    private readonly IRenderTransport _transport;

    internal EditingChannel(string pipeName, string token, string clientId)
        : this(new NamedPipeRenderClientTransport(pipeName, token, clientId), clientId)
    {
    }

    internal EditingChannel(IRenderTransport transport, string clientId)
    {
        ClientId = clientId;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    internal string ClientId { get; }

    internal ValueTask<RenderCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, RenderCapabilities>(EditingOperation.GetCapabilities, new(), cancellationToken);

    internal ValueTask<EditingProjectState> GetProjectStateAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, EditingProjectState>(EditingOperation.GetProjectState, new(), cancellationToken);

    internal ValueTask<EditingRevision> GetRevisionAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, EditingRevision>(EditingOperation.GetRevision, new(), cancellationToken);

    internal ValueTask<EditingRevision> ApplyDraftStateAsync(ApplyDraftStateRequest request, CancellationToken cancellationToken = default)
        => SendAsync<ApplyDraftStateRequest, EditingRevision>(EditingOperation.ApplyDraftState, request, cancellationToken);

    internal ValueTask<EditingRevision> SaveProjectAsync(SaveEditingProjectRequest request, CancellationToken cancellationToken = default)
        => SendAsync<SaveEditingProjectRequest, EditingRevision>(EditingOperation.SaveProject, request, cancellationToken);

    internal ValueTask<EditingRevision> CancelPendingSaveAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, EditingRevision>(EditingOperation.CancelPendingSave, new(), cancellationToken);

    internal ValueTask<ProjectEditResponse> ExecuteProjectEditAsync(ProjectEditRequest request, CancellationToken cancellationToken = default)
        => SendAsync<ProjectEditRequest, ProjectEditResponse>(EditingOperation.ExecuteProjectEdit, request, cancellationToken);

    internal ValueTask<ProjectHistory> GetProjectHistoryAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, ProjectHistory>(EditingOperation.GetProjectHistory, new(), cancellationToken);

    internal ValueTask<HistoryGraphResponse> GetHistoryGraphAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, HistoryGraphResponse>(EditingOperation.GetHistoryGraph, new(), cancellationToken);

    internal ValueTask<EditingRevision> UndoAsync(CancellationToken cancellationToken = default)
        => SendAsync<EditingSnapshotRequest, EditingRevision>(EditingOperation.Undo, new(), cancellationToken);

    internal ValueTask<EditingRevision> RedoAsync(CancellationToken cancellationToken = default)
        => SendAsync<EditingSnapshotRequest, EditingRevision>(EditingOperation.Redo, new(), cancellationToken);

    internal ValueTask<EditingRevision> RestoreSnapshotAsync(Guid snapshotId, CancellationToken cancellationToken = default)
        => SendAsync<EditingSnapshotRequest, EditingRevision>(EditingOperation.RestoreSnapshot, new() { SnapshotId = snapshotId }, cancellationToken);

    internal ValueTask<AssetLibrariesResponse> GetAssetLibrariesAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, AssetLibrariesResponse>(EditingOperation.GetAssetLibraries, new(), cancellationToken);

    internal ValueTask<AssetLibraryResponse> ManageAssetsAsync(AssetLibraryRequest request, CancellationToken cancellationToken = default)
        => SendAsync<AssetLibraryRequest, AssetLibraryResponse>(EditingOperation.ManageAssets, request, cancellationToken);

    internal ValueTask<EffectPanelResponse> GetClipEffectPanelAsync(EffectPanelRequest request, CancellationToken cancellationToken = default)
        => SendAsync<EffectPanelRequest, EffectPanelResponse>(EditingOperation.GetClipEffectPanel, request, cancellationToken);

    internal ValueTask<EffectGraphResponse> ValidateEffectGraphAsync(EffectGraphRequest request, CancellationToken cancellationToken = default)
        => SendAsync<EffectGraphRequest, EffectGraphResponse>(EditingOperation.ValidateEffectGraph, request, cancellationToken);

    internal ValueTask<RenderProjectStateResponse> GetRenderProjectStateAsync(RenderProjectStateRequest request, CancellationToken cancellationToken = default)
        => SendAsync<RenderProjectStateRequest, RenderProjectStateResponse>(EditingOperation.GetRenderProjectState, request, cancellationToken);

    internal ValueTask<EditingSessionInfo> GetSessionInfoAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, EditingSessionInfo>(EditingOperation.GetSessionInfo, new(), cancellationToken);

    internal ValueTask<CreateEditingSessionResponse> CreateEditingSessionAsync(CreateEditingSessionRequest request, CancellationToken cancellationToken = default)
        => SendAsync<CreateEditingSessionRequest, CreateEditingSessionResponse>(EditingOperation.CreateEditingSession, request, cancellationToken);

    internal ValueTask<EditingSessionListResponse> ListEditingSessionsAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, EditingSessionListResponse>(EditingOperation.ListEditingSessions, new(), cancellationToken);

    internal ValueTask<EmptyResponse> RevokeEditingSessionAsync(RevokeEditingSessionRequest request, CancellationToken cancellationToken = default)
        => SendAsync<RevokeEditingSessionRequest, EmptyResponse>(EditingOperation.RevokeEditingSession, request, cancellationToken);

    internal ValueTask<ClipLockMutationResponse> AcquireClipLocksAsync(AcquireClipLocksRequest request, CancellationToken cancellationToken = default)
        => SendAsync<AcquireClipLocksRequest, ClipLockMutationResponse>(EditingOperation.AcquireClipLocks, request, cancellationToken);

    internal ValueTask<ClipLockMutationResponse> ReleaseClipLocksAsync(ReleaseClipLocksRequest request, CancellationToken cancellationToken = default)
        => SendAsync<ReleaseClipLocksRequest, ClipLockMutationResponse>(EditingOperation.ReleaseClipLocks, request, cancellationToken);

    internal ValueTask<ClipLockListResponse> GetClipLocksAsync(CancellationToken cancellationToken = default)
        => SendAsync<EmptyRequest, ClipLockListResponse>(EditingOperation.GetClipLocks, new(), cancellationToken);

    internal ValueTask<SlaveProfileStateResponse> AcquireShadowEditAsync(AcquireShadowEditRequest request, CancellationToken cancellationToken = default)
        => SendAsync<AcquireShadowEditRequest, SlaveProfileStateResponse>(EditingOperation.AcquireShadowEdit, request, cancellationToken);

    internal ValueTask<EditingProjectState> SyncSlaveProfileAsync(SyncSlaveProfileRequest request, CancellationToken cancellationToken = default)
        => SendAsync<SyncSlaveProfileRequest, EditingProjectState>(EditingOperation.SyncSlaveProfile, request, cancellationToken);

    internal ValueTask<EmptyResponse> CreateAdditionalPipeAsync(CreateEditingPipeRequest request, CancellationToken cancellationToken = default)
        => SendAsync<CreateEditingPipeRequest, EmptyResponse>(EditingOperation.CreateAdditionalPipe, request, cancellationToken);

    private async ValueTask<TResponse> SendAsync<TRequest, TResponse>(EditingOperation operation, TRequest payload,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var response = await _transport.SendAsync(new RenderRequestEnvelope
        {
            RequestId = requestId,
            ProtocolVersion = RenderProtocol.CurrentVersion,
            ClientId = ClientId,
            OperationCode = (int)operation,
            Payload = RenderRpcSerializer.Serialize(payload),
        }, cancellationToken).ConfigureAwait(false);
        // An HTTP 401 can arrive as a protobuf envelope without a request ID. Preserve the
        // unauthorized error instead of reporting a misleading request-ID mismatch.
        bool unauthenticated = response.RequestId == Guid.Empty && response.Error?.Code == RenderErrorCode.Unauthorized;
        if (response.RequestId != requestId && !unauthenticated)
            throw new RenderPipeException($"Editing RPC response request ID mismatch for {operation}.");
        if (response.Error is { } error) throw new RenderRpcException(error);
        return RenderRpcSerializer.Deserialize<TResponse>(response.Payload);
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
