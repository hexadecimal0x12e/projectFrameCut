using ProtoBuf;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace projectFrameCut.Render.Contracts;

public interface IRpcDispatcher
{
    ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default);
}

public interface IRenderService : IRpcDispatcher { }

public interface IRenderTransport : IAsyncDisposable
{
    ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default);
}

public interface IRenderDuplexTransport : IRenderTransport
{
    IRenderService? CallbackService { get; set; }
}

/// <summary>
/// Implemented by a server dispatcher that accepts client-provided RPC capabilities
/// (for example <see cref="IFilePayloadProvider"/>) over the current duplex connection.
/// The returned handle must be disposed when the connection closes.
/// </summary>
public interface IRpcCallbackConnectionHost
{
    IDisposable Connect(string clientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback);
}

public interface IExternalVideoSourceProvider
{
    IReadOnlyList<ExternalVideoSourceDescriptor> Sources { get; }
    ValueTask<ExternalVideoSourceInstance> CreateAsync(ExternalVideoSourceCreateRequest request, CancellationToken cancellationToken = default);
    ValueTask<ExternalVideoSourceInstance> InitializeAsync(ExternalVideoSourceStateRequest request, CancellationToken cancellationToken = default);
    ValueTask<ExternalVideoFrame> ReadFrameAsync(ExternalVideoSourceReadRequest request, CancellationToken cancellationToken = default);
    ValueTask ReleaseAsync(ExternalVideoSourceStateRequest request, CancellationToken cancellationToken = default);
}

public interface IRenderClient : IAsyncDisposable
{
    ValueTask RegisterExternalMaskSourcesAsync(RegisterExternalMaskSourcesRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This render client does not support external mask sources."));
    ValueTask UnregisterExternalMaskSourcesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This render client does not support external mask sources."));
    ValueTask<ExternalMaskSourceCatalog> ListExternalMaskSourcesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException<ExternalMaskSourceCatalog>(new NotSupportedException("This render client does not support external mask sources."));
    ValueTask<ExternalVideoFrame> ProcessExternalMaskAsync(ExternalMaskSourceProcessRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException<ExternalVideoFrame>(new NotSupportedException("This render client does not support external mask sources."));
    ValueTask RegisterExternalAudioSourcesAsync(RegisterExternalAudioSourcesRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This render client does not support external audio sources."));
    ValueTask UnregisterExternalAudioSourcesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This render client does not support external audio sources."));
    ValueTask<ExternalAudioSourceCatalog> ListExternalAudioSourcesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException<ExternalAudioSourceCatalog>(new NotSupportedException("This render client does not support external audio sources."));
    ValueTask<ExternalVideoSourceClientCatalog> ListExternalVideoSourceClientsAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException<ExternalVideoSourceClientCatalog>(new NotSupportedException("This render client does not support external source management."));
    ValueTask<EmptyResponse> ManageExternalVideoSourceClientAsync(ManageExternalVideoSourceClientRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException<EmptyResponse>(new NotSupportedException("This render client does not support external source management."));
    ValueTask<ProjectExternalSourceCatalog> ListProjectExternalSourcesAsync(ProjectExternalSourceCatalogRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException<ProjectExternalSourceCatalog>(new NotSupportedException("This render client does not support project external sources."));
    ValueTask<ProjectExternalSourceCatalog> SetProjectExternalSourcesAsync(SetProjectExternalSourcesRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromException<ProjectExternalSourceCatalog>(new NotSupportedException("This render client does not support project external sources."));
    string ClientId { get; }
    ValueTask<GuiProjectSession> RegisterGuiProjectAsync(GuiProjectSession request, CancellationToken cancellationToken = default);
    ValueTask<EmptyResponse> UnregisterGuiProjectAsync(GuiProjectSession request, CancellationToken cancellationToken = default);
    ValueTask<GuiProjectWork> GetGuiProjectWorkAsync(GuiProjectSession request, CancellationToken cancellationToken = default);
    ValueTask<EmptyResponse> CompleteGuiProjectWorkAsync(GuiProjectResult request, CancellationToken cancellationToken = default);
    ValueTask<GuiProjectResult> InvokeGuiProjectAsync(GuiProjectRequest request, CancellationToken cancellationToken = default);
    ValueTask<GuiProjectSession> GetGuiProjectSessionAsync(EmptyRequest request, CancellationToken cancellationToken = default);
    ValueTask<CreateAdditionalPipeResponse> CreateGuiProjectPipeAsync(GuiProjectSession request, CancellationToken cancellationToken = default);
    ValueTask<CreateAdditionalPipeResponse> CreateGuiProjectPipeAsync(CreateGuiProjectPipeRequest request, CancellationToken cancellationToken = default);
    ValueTask<ProjectHistory> GetProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken cancellationToken = default);
    ValueTask<ProjectHistoryState> UndoProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken cancellationToken = default);
    ValueTask<ProjectHistoryState> RedoProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken cancellationToken = default);
    ValueTask<ProjectHistoryState> RestoreProjectHistoryAsync(RestoreProjectHistoryRequest request, CancellationToken cancellationToken = default);
    ValueTask<CreateAdditionalPipeResponse> CreateAdditionalPipeAsync(CancellationToken cancellationToken = default);
    ValueTask<PendingExternalRpcRequest> GetExternalRpcRequestAsync(CancellationToken cancellationToken = default);
    ValueTask ResolveExternalRpcRequestAsync(ResolveExternalRpcRequest request, CancellationToken cancellationToken = default);
    ValueTask RegisterExternalVideoSourcesAsync(RegisterExternalVideoSourcesRequest request, CancellationToken cancellationToken = default);
    ValueTask UnregisterExternalVideoSourcesAsync(CancellationToken cancellationToken = default);
    ValueTask<ExternalVideoSourceCatalog> ListExternalVideoSourcesAsync(CancellationToken cancellationToken = default);
    ValueTask<RenderCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
    ValueTask<RenderSession> OpenProjectAsync(OpenProjectRequest request, CancellationToken cancellationToken = default);
    ValueTask CloseProjectAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<ProjectSnapshot> GetProjectSnapshotAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<TimelineSnapshot> GetTimelineAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<AssetMetadata> GetAssetMetadataAsync(AssetMetadataRequest request, CancellationToken cancellationToken = default);
    ValueTask<EffectCatalog> GetAvailableEffectsAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<ContentCatalog> GetContentCatalogAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromException<ContentCatalog>(new NotSupportedException("This render client does not support content catalogs."));
    ValueTask<RenderArtifact> RenderTimelineFrameAsync(TimelineFrameRequest request, CancellationToken cancellationToken = default);
    ValueTask<RenderArtifact> RenderTimelineSegmentAsync(TimelineSegmentRequest request, CancellationToken cancellationToken = default);
    ValueTask<RenderArtifact> RenderAudioSegmentAsync(AudioSegmentRequest request, CancellationToken cancellationToken = default);
    ValueTask<PreviewAudioClock> ControlPreviewAudioAsync(PreviewAudioCommandRequest request, CancellationToken cancellationToken = default);
    ValueTask<PreviewAudioClock> GetPreviewAudioClockAsync(PreviewAudioClockRequest request, CancellationToken cancellationToken = default);
    ValueTask<RenderArtifact> RenderClipPreviewAsync(ClipPreviewRequest request, CancellationToken cancellationToken = default);
    ValueTask<TimelineThumbnailsResponse> GenerateTimelineThumbnailsAsync(TimelineThumbnailsRequest request, CancellationToken cancellationToken = default) => ValueTask.FromException<TimelineThumbnailsResponse>(new NotSupportedException("This render client does not support timeline thumbnails."));
    ValueTask<EffectBindingPreviewResponse> RenderEffectBindingPreviewAsync(EffectBindingPreviewRequest request, CancellationToken cancellationToken = default) => ValueTask.FromException<EffectBindingPreviewResponse>(new NotSupportedException("This render client does not support effect binding previews."));
    ValueTask<EffectTryoutResponse> RenderEffectTryoutAsync(EffectTryoutRequest request, CancellationToken cancellationToken = default) => ValueTask.FromException<EffectTryoutResponse>(new NotSupportedException("This render client does not support effect tryout."));
    ValueTask<ClipPreviewBatchResponse> RenderClipPreviewBatchAsync(ClipPreviewBatchRequest request, CancellationToken cancellationToken = default);
    ValueTask<DynamicPreviewSession> StartDynamicPreviewAsync(StartDynamicPreviewRequest request, CancellationToken cancellationToken = default);
    ValueTask StopDynamicPreviewAsync(StopDynamicPreviewRequest request, CancellationToken cancellationToken = default);
    DynamicPreviewClock? GetDynamicPreviewClock(Guid sessionId, Guid playbackId);
    ValueTask<RenderJob> RenderProjectAsync(RenderProjectRequest request, CancellationToken cancellationToken = default);
    ValueTask<RenderJob> GetJobStatusAsync(Guid jobId, CancellationToken cancellationToken = default);
    ValueTask<RenderJob> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default);
    ValueTask<List<RenderJob>> ListRenderJobsAsync(ListRenderJobsRequest request, CancellationToken cancellationToken = default);
    ValueTask ReleaseArtifactAsync(ArtifactRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessProjectSnapshot> OpenHeadlessProjectAsync(OpenHeadlessProjectRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessProjectSnapshot> GetHeadlessProjectSnapshotAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<HeadlessProjectSnapshot> ReloadHeadlessProjectAsync(HeadlessMutationPrecondition request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessProjectSnapshot> ApplyHeadlessProjectSnapshotAsync(ApplyHeadlessProjectSnapshotRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> ListHeadlessClipsAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> GetHeadlessClipAsync(HeadlessClipRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> UpsertHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> MoveHeadlessClipAsync(MoveHeadlessClipRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> PatchHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> DeleteHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> AddOrReplaceHeadlessEffectAsync(HeadlessClipMutationRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> RemoveHeadlessEffectAsync(RemoveHeadlessEffectRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> AddOrReplaceHeadlessEffectProviderAsync(HeadlessClipMutationRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> RemoveHeadlessEffectProviderAsync(RemoveHeadlessEffectProviderRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessProjectSnapshot> SaveHeadlessProjectAsync(HeadlessSaveProjectRequest request, CancellationToken cancellationToken = default);
    ValueTask<HeadlessJsonResponse> ApplyHeadlessProjectEditAsync(HeadlessProjectEditRequest request, CancellationToken cancellationToken = default);
    ValueTask<EffectGroupSerializeResponse> SerializeEffectGroupAsync(EffectGroupSerializeRequest request, CancellationToken cancellationToken = default);
    ValueTask<ExternalSourcePathResponse> CreateExternalSourcePathAsync(ExternalSourcePathRequest request, CancellationToken cancellationToken = default);
    ValueTask<ImportVectorFileResponse> ImportVectorFileAsync(ImportVectorFileRequest request, CancellationToken cancellationToken = default);

    ValueTask TestingBackendCrashAsync(CancellationToken cancellationToken = default) => ValueTask.FromException(new NotSupportedException("This render client does not support backend crash testing."));
    ValueTask<EmptyResponse> ForceCollectAsync(CancellationToken cancellationToken = default);
}

public sealed class DirectRenderTransport : IRenderNotificationTransport, IRenderDuplexTransport
{
    private readonly IRpcDispatcher _service;
    private readonly IRpcCallbackConnectionHost? _callbackHost;
    private IRenderService? _callbackService;
    private IDisposable? _callbackRegistration;

    public DirectRenderTransport(IRpcDispatcher service, IRpcCallbackConnectionHost? callbackHost = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _callbackHost = callbackHost;
    }

    public string? ClientId { get; set; }

    public event Action<DynamicPreviewClock>? DynamicPreviewClockReceived;

    public IRenderService? CallbackService
    {
        get => _callbackService;
        set
        {
            _callbackService = value;
            _callbackRegistration?.Dispose();
            _callbackRegistration = null;
            if (value is not null && _callbackHost is not null && !string.IsNullOrWhiteSpace(ClientId))
                _callbackRegistration = _callbackHost.Connect(ClientId, InvokeCallbackAsync);
        }
    }

    public async ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        var isolatedRequest = RenderRpcSerializer.Clone(request);
        var response = await Task.Run(async () =>
        {
            using var notifications = RenderRpcNotifications.UseDynamicPreviewClockSender(PublishDynamicPreviewClockAsync);
            return await _service.DispatchAsync(isolatedRequest, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return RenderRpcSerializer.Clone(response);
    }

    private async ValueTask<RenderResponseEnvelope> InvokeCallbackAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
    {
        if (_callbackService is null)
            return new()
            {
                RequestId = request.RequestId,
                Error = new() { Code = RenderErrorCode.Unsupported, Message = "This client does not provide RPC capabilities." }
            };
        var isolated = RenderRpcSerializer.Clone(request);
        return RenderRpcSerializer.Clone(await _callbackService.DispatchAsync(isolated, cancellationToken).ConfigureAwait(false));
    }

    private ValueTask PublishDynamicPreviewClockAsync(DynamicPreviewClock clock, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DynamicPreviewClockReceived?.Invoke(RenderRpcSerializer.Clone(clock));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _callbackRegistration?.Dispose();
        _callbackRegistration = null;
        return ValueTask.CompletedTask;
    }
}

public sealed class RenderClient : IRenderClient
{
    public ValueTask<ProjectExternalSourceCatalog> ListProjectExternalSourcesAsync(ProjectExternalSourceCatalogRequest request, CancellationToken ct = default) => SendAsync<ProjectExternalSourceCatalogRequest, ProjectExternalSourceCatalog>(RenderOperation.ListProjectExternalSources, request, ct);
    public ValueTask<ProjectExternalSourceCatalog> SetProjectExternalSourcesAsync(SetProjectExternalSourcesRequest request, CancellationToken ct = default) => SendAsync<SetProjectExternalSourcesRequest, ProjectExternalSourceCatalog>(RenderOperation.SetProjectExternalSources, request, ct);
    private readonly IRenderTransport _transport;
    private readonly ExternalSourceCallbackService? _callbackService;
    private readonly ConcurrentDictionary<Guid, DynamicPreviewClock> _dynamicPreviewClocks = new();

    public RenderClient(IRenderTransport transport, string? clientId = null, IExternalVideoSourceProvider? externalVideoSourceProvider = null)
        : this(transport, clientId, externalVideoSourceProvider, null) { }

    public RenderClient(IRenderTransport transport, string? clientId, IExternalVideoSourceProvider? externalVideoSourceProvider,
        IExternalAudioSourceProvider? externalAudioSourceProvider)
        : this(transport, clientId, externalVideoSourceProvider, externalAudioSourceProvider, null) { }

    public RenderClient(IRenderTransport transport, string? clientId, IExternalVideoSourceProvider? externalVideoSourceProvider,
        IExternalAudioSourceProvider? externalAudioSourceProvider, IExternalMaskSourceProvider? externalMaskSourceProvider)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        ClientId = string.IsNullOrWhiteSpace(clientId) ? $"client-{Guid.NewGuid():N}" : clientId;
        externalAudioSourceProvider ??= externalVideoSourceProvider as IExternalAudioSourceProvider;
        externalMaskSourceProvider ??= externalVideoSourceProvider as IExternalMaskSourceProvider ?? externalAudioSourceProvider as IExternalMaskSourceProvider;
        if (externalVideoSourceProvider is not null || externalAudioSourceProvider is not null || externalMaskSourceProvider is not null)
        {
            if (transport is not IRenderDuplexTransport duplex)
                throw new NotSupportedException("External sources require a duplex render transport.");
            _callbackService = new(externalVideoSourceProvider, externalAudioSourceProvider, externalMaskSourceProvider);
            duplex.CallbackService = _callbackService;
        }
        if (transport is IRenderNotificationTransport notifications)
            notifications.DynamicPreviewClockReceived += ReceiveDynamicPreviewClock;
    }

    public ValueTask<GuiProjectSession> RegisterGuiProjectAsync(GuiProjectSession request, CancellationToken ct = default) => SendAsync<GuiProjectSession, GuiProjectSession>(RenderOperation.RegisterGuiProject, request, ct);
    public ValueTask<EmptyResponse> UnregisterGuiProjectAsync(GuiProjectSession request, CancellationToken ct = default) => SendAsync<GuiProjectSession, EmptyResponse>(RenderOperation.UnregisterGuiProject, request, ct);
    public ValueTask<GuiProjectWork> GetGuiProjectWorkAsync(GuiProjectSession request, CancellationToken ct = default) => SendAsync<GuiProjectSession, GuiProjectWork>(RenderOperation.GetGuiProjectWork, request, ct);
    public ValueTask<EmptyResponse> CompleteGuiProjectWorkAsync(GuiProjectResult request, CancellationToken ct = default) => SendAsync<GuiProjectResult, EmptyResponse>(RenderOperation.CompleteGuiProjectWork, request, ct);
    public ValueTask<GuiProjectResult> InvokeGuiProjectAsync(GuiProjectRequest request, CancellationToken ct = default) => SendAsync<GuiProjectRequest, GuiProjectResult>(RenderOperation.InvokeGuiProject, request, ct);
    public ValueTask<GuiProjectSession> GetGuiProjectSessionAsync(EmptyRequest request, CancellationToken ct = default) => SendAsync<EmptyRequest, GuiProjectSession>(RenderOperation.GetGuiProjectSession, request, ct);
    public ValueTask<CreateAdditionalPipeResponse> CreateGuiProjectPipeAsync(GuiProjectSession request, CancellationToken ct = default) => SendAsync<GuiProjectSession, CreateAdditionalPipeResponse>(RenderOperation.CreateGuiProjectPipe, request, ct);
    public ValueTask<CreateAdditionalPipeResponse> CreateGuiProjectPipeAsync(CreateGuiProjectPipeRequest request, CancellationToken ct = default) => SendAsync<CreateGuiProjectPipeRequest, CreateAdditionalPipeResponse>(RenderOperation.CreateGuiProjectPipe, request, ct);
    public ValueTask<ProjectHistory> GetProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken ct = default) => SendAsync<ProjectHistoryRequest, ProjectHistory>(RenderOperation.GetProjectHistory, request, ct);
    public ValueTask<ProjectHistoryState> UndoProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken ct = default) => SendAsync<ProjectHistoryRequest, ProjectHistoryState>(RenderOperation.UndoProjectHistory, request, ct);
    public ValueTask<ProjectHistoryState> RedoProjectHistoryAsync(ProjectHistoryRequest request, CancellationToken ct = default) => SendAsync<ProjectHistoryRequest, ProjectHistoryState>(RenderOperation.RedoProjectHistory, request, ct);
    public ValueTask<ProjectHistoryState> RestoreProjectHistoryAsync(RestoreProjectHistoryRequest request, CancellationToken ct = default) => SendAsync<RestoreProjectHistoryRequest, ProjectHistoryState>(RenderOperation.RestoreProjectHistory, request, ct);
    public ValueTask<CreateAdditionalPipeResponse> CreateAdditionalPipeAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, CreateAdditionalPipeResponse>(RenderOperation.CreateAdditionalPipe, new(), ct);
    public ValueTask<PendingExternalRpcRequest> GetExternalRpcRequestAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, PendingExternalRpcRequest>(RenderOperation.GetExternalRpcRequest, new(), ct);
    public async ValueTask ResolveExternalRpcRequestAsync(ResolveExternalRpcRequest request, CancellationToken ct = default) => _ = await SendAsync<ResolveExternalRpcRequest, EmptyResponse>(RenderOperation.ResolveExternalRpcRequest, request, ct).ConfigureAwait(false);
    public async ValueTask RegisterExternalVideoSourcesAsync(RegisterExternalVideoSourcesRequest request, CancellationToken ct = default) => _ = await SendAsync<RegisterExternalVideoSourcesRequest, EmptyResponse>(RenderOperation.RegisterExternalVideoSources, request, ct).ConfigureAwait(false);
    public async ValueTask RegisterExternalMaskSourcesAsync(RegisterExternalMaskSourcesRequest request, CancellationToken ct = default) => _ = await SendAsync<RegisterExternalMaskSourcesRequest, EmptyResponse>(RenderOperation.RegisterExternalMaskSources, request, ct).ConfigureAwait(false);
    public async ValueTask UnregisterExternalMaskSourcesAsync(CancellationToken ct = default) => _ = await SendAsync<EmptyRequest, EmptyResponse>(RenderOperation.UnregisterExternalMaskSources, new(), ct).ConfigureAwait(false);
    public ValueTask<ExternalMaskSourceCatalog> ListExternalMaskSourcesAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, ExternalMaskSourceCatalog>(RenderOperation.ListExternalMaskSources, new(), ct);
    public ValueTask<ExternalVideoFrame> ProcessExternalMaskAsync(ExternalMaskSourceProcessRequest request, CancellationToken ct = default) => SendAsync<ExternalMaskSourceProcessRequest, ExternalVideoFrame>(RenderOperation.ExternalMaskSourceProcess, request, ct);
    public async ValueTask UnregisterExternalVideoSourcesAsync(CancellationToken ct = default) => _ = await SendAsync<EmptyRequest, EmptyResponse>(RenderOperation.UnregisterExternalVideoSources, new(), ct).ConfigureAwait(false);
    public ValueTask<ExternalVideoSourceCatalog> ListExternalVideoSourcesAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, ExternalVideoSourceCatalog>(RenderOperation.ListExternalVideoSources, new(), ct);
    public async ValueTask RegisterExternalAudioSourcesAsync(RegisterExternalAudioSourcesRequest request, CancellationToken ct = default) => _ = await SendAsync<RegisterExternalAudioSourcesRequest, EmptyResponse>(RenderOperation.RegisterExternalAudioSources, request, ct).ConfigureAwait(false);
    public async ValueTask UnregisterExternalAudioSourcesAsync(CancellationToken ct = default) => _ = await SendAsync<EmptyRequest, EmptyResponse>(RenderOperation.UnregisterExternalAudioSources, new(), ct).ConfigureAwait(false);
    public ValueTask<ExternalAudioSourceCatalog> ListExternalAudioSourcesAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, ExternalAudioSourceCatalog>(RenderOperation.ListExternalAudioSources, new(), ct);
    public ValueTask<ExternalVideoSourceClientCatalog> ListExternalVideoSourceClientsAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, ExternalVideoSourceClientCatalog>(RenderOperation.ListExternalVideoSourceClients, new(), ct);
    public ValueTask<EmptyResponse> ManageExternalVideoSourceClientAsync(ManageExternalVideoSourceClientRequest request, CancellationToken ct = default) => SendAsync<ManageExternalVideoSourceClientRequest, EmptyResponse>(RenderOperation.ManageExternalVideoSourceClient, request, ct);
    public string ClientId { get; }

    public ValueTask<RenderCapabilities> GetCapabilitiesAsync(CancellationToken ct = default) => SendAsync<EmptyRequest, RenderCapabilities>(RenderOperation.GetCapabilities, new(), ct);
    public async ValueTask TestingBackendCrashAsync(CancellationToken ct = default) => _ = await SendAsync<EmptyRequest, EmptyResponse>(RenderOperation.TestingBackendCrash, new(), ct).ConfigureAwait(false);
    public async ValueTask<EmptyResponse> ForceCollectAsync(CancellationToken ct = default) => _ = await SendAsync<EmptyRequest, EmptyResponse>(RenderOperation.ForceCollect, new(), ct).ConfigureAwait(false);
    public ValueTask<RenderSession> OpenProjectAsync(OpenProjectRequest request, CancellationToken ct = default) => SendAsync<OpenProjectRequest, RenderSession>(RenderOperation.OpenProject, request, ct);
    public async ValueTask CloseProjectAsync(Guid sessionId, CancellationToken ct = default) { _ = await SendAsync<SessionRequest, EmptyResponse>(RenderOperation.CloseProject, new() { SessionId = sessionId }, ct).ConfigureAwait(false); }
    public ValueTask<ProjectSnapshot> GetProjectSnapshotAsync(Guid sessionId, CancellationToken ct = default) => SendAsync<SessionRequest, ProjectSnapshot>(RenderOperation.GetProjectSnapshot, new() { SessionId = sessionId }, ct);
    public ValueTask<TimelineSnapshot> GetTimelineAsync(Guid sessionId, CancellationToken ct = default) => SendAsync<SessionRequest, TimelineSnapshot>(RenderOperation.GetTimeline, new() { SessionId = sessionId }, ct);
    public ValueTask<AssetMetadata> GetAssetMetadataAsync(AssetMetadataRequest request, CancellationToken ct = default) => SendAsync<AssetMetadataRequest, AssetMetadata>(RenderOperation.GetAssetMetadata, request, ct);
    public ValueTask<EffectCatalog> GetAvailableEffectsAsync(Guid sessionId, CancellationToken ct = default) => SendAsync<EffectCatalogRequest, EffectCatalog>(RenderOperation.GetAvailableEffects, new() { SessionId = sessionId }, ct);
    public ValueTask<ContentCatalog> GetContentCatalogAsync(CancellationToken ct = default) => SendAsync<ContentCatalogRequest, ContentCatalog>(RenderOperation.GetContentCatalog, new(), ct);
    public ValueTask<RenderArtifact> RenderTimelineFrameAsync(TimelineFrameRequest request, CancellationToken ct = default) => SendAsync<TimelineFrameRequest, RenderArtifact>(RenderOperation.RenderTimelineFrame, request, ct);
    public ValueTask<RenderArtifact> RenderTimelineSegmentAsync(TimelineSegmentRequest request, CancellationToken ct = default) => SendAsync<TimelineSegmentRequest, RenderArtifact>(RenderOperation.RenderTimelineSegment, request, ct);
    public ValueTask<RenderArtifact> RenderAudioSegmentAsync(AudioSegmentRequest request, CancellationToken ct = default) => SendAsync<AudioSegmentRequest, RenderArtifact>(RenderOperation.RenderAudioSegment, request, ct);
    public ValueTask<PreviewAudioClock> ControlPreviewAudioAsync(PreviewAudioCommandRequest request, CancellationToken ct = default) => SendAsync<PreviewAudioCommandRequest, PreviewAudioClock>(RenderOperation.ControlPreviewAudio, request, ct);
    public ValueTask<PreviewAudioClock> GetPreviewAudioClockAsync(PreviewAudioClockRequest request, CancellationToken ct = default) => SendAsync<PreviewAudioClockRequest, PreviewAudioClock>(RenderOperation.GetPreviewAudioClock, request, ct);
    public ValueTask<RenderArtifact> RenderClipPreviewAsync(ClipPreviewRequest request, CancellationToken ct = default) => SendAsync<ClipPreviewRequest, RenderArtifact>(RenderOperation.RenderClipPreview, request, ct);
    public ValueTask<TimelineThumbnailsResponse> GenerateTimelineThumbnailsAsync(TimelineThumbnailsRequest request, CancellationToken ct = default) => SendAsync<TimelineThumbnailsRequest, TimelineThumbnailsResponse>(RenderOperation.GenerateTimelineThumbnails, request, ct);
    public ValueTask<EffectBindingPreviewResponse> RenderEffectBindingPreviewAsync(EffectBindingPreviewRequest request, CancellationToken ct = default) => SendAsync<EffectBindingPreviewRequest, EffectBindingPreviewResponse>(RenderOperation.RenderEffectBindingPreview, request, ct);
    public ValueTask<EffectTryoutResponse> RenderEffectTryoutAsync(EffectTryoutRequest request, CancellationToken ct = default) => SendAsync<EffectTryoutRequest, EffectTryoutResponse>(RenderOperation.RenderEffectTryout, request, ct);
    public ValueTask<ClipPreviewBatchResponse> RenderClipPreviewBatchAsync(ClipPreviewBatchRequest request, CancellationToken ct = default) => SendAsync<ClipPreviewBatchRequest, ClipPreviewBatchResponse>(RenderOperation.RenderClipPreviewBatch, request, ct);
    public ValueTask<DynamicPreviewSession> StartDynamicPreviewAsync(StartDynamicPreviewRequest request, CancellationToken ct = default) => SendAsync<StartDynamicPreviewRequest, DynamicPreviewSession>(RenderOperation.StartDynamicPreview, request, ct);
    public async ValueTask StopDynamicPreviewAsync(StopDynamicPreviewRequest request, CancellationToken ct = default) { _ = await SendAsync<StopDynamicPreviewRequest, EmptyResponse>(RenderOperation.StopDynamicPreview, request, ct).ConfigureAwait(false); }
    public DynamicPreviewClock? GetDynamicPreviewClock(Guid sessionId, Guid playbackId)
        => _dynamicPreviewClocks.TryGetValue(sessionId, out var clock) && clock.PlaybackId == playbackId ? clock : null;

    private void ReceiveDynamicPreviewClock(DynamicPreviewClock clock) => _dynamicPreviewClocks[clock.SessionId] = clock;
    public ValueTask<RenderJob> RenderProjectAsync(RenderProjectRequest request, CancellationToken ct = default) => SendAsync<RenderProjectRequest, RenderJob>(RenderOperation.RenderProject, request, ct);
    public ValueTask<RenderJob> GetJobStatusAsync(Guid jobId, CancellationToken ct = default) => SendAsync<JobRequest, RenderJob>(RenderOperation.GetJobStatus, new() { JobId = jobId }, ct);
    public ValueTask<RenderJob> CancelJobAsync(Guid jobId, CancellationToken ct = default) => SendAsync<JobRequest, RenderJob>(RenderOperation.CancelJob, new() { JobId = jobId }, ct);
    public ValueTask<List<RenderJob>> ListRenderJobsAsync(ListRenderJobsRequest request, CancellationToken ct = default) => SendAsync<ListRenderJobsRequest, List<RenderJob>>(RenderOperation.ListRenderJobs, request, ct);
    public async ValueTask ReleaseArtifactAsync(ArtifactRequest request, CancellationToken ct = default) { _ = await SendAsync<ArtifactRequest, EmptyResponse>(RenderOperation.ReleaseArtifact, request, ct).ConfigureAwait(false); }
    public ValueTask<HeadlessProjectSnapshot> OpenHeadlessProjectAsync(OpenHeadlessProjectRequest request, CancellationToken ct = default) => SendAsync<OpenHeadlessProjectRequest, HeadlessProjectSnapshot>(RenderOperation.OpenHeadlessProject, request, ct);
    public ValueTask<HeadlessProjectSnapshot> GetHeadlessProjectSnapshotAsync(Guid sessionId, CancellationToken ct = default) => SendAsync<HeadlessSessionRequest, HeadlessProjectSnapshot>(RenderOperation.GetHeadlessProjectSnapshot, new() { SessionId = sessionId }, ct);
    public ValueTask<HeadlessProjectSnapshot> ReloadHeadlessProjectAsync(HeadlessMutationPrecondition request, CancellationToken ct = default) => SendAsync<HeadlessMutationPrecondition, HeadlessProjectSnapshot>(RenderOperation.ReloadHeadlessProject, request, ct);
    public ValueTask<HeadlessProjectSnapshot> ApplyHeadlessProjectSnapshotAsync(ApplyHeadlessProjectSnapshotRequest request, CancellationToken ct = default) => SendAsync<ApplyHeadlessProjectSnapshotRequest, HeadlessProjectSnapshot>(RenderOperation.ApplyHeadlessProjectSnapshot, request, ct);
    public ValueTask<HeadlessJsonResponse> ListHeadlessClipsAsync(Guid sessionId, CancellationToken ct = default) => SendAsync<HeadlessSessionRequest, HeadlessJsonResponse>(RenderOperation.ListHeadlessClips, new() { SessionId = sessionId }, ct);
    public ValueTask<HeadlessJsonResponse> GetHeadlessClipAsync(HeadlessClipRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipRequest, HeadlessJsonResponse>(RenderOperation.GetHeadlessClip, request, ct);
    public ValueTask<HeadlessJsonResponse> UpsertHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipMutationRequest, HeadlessJsonResponse>(RenderOperation.UpsertHeadlessClip, request, ct);
    public ValueTask<HeadlessJsonResponse> MoveHeadlessClipAsync(MoveHeadlessClipRequest request, CancellationToken ct = default) => SendAsync<MoveHeadlessClipRequest, HeadlessJsonResponse>(RenderOperation.MoveHeadlessClip, request, ct);
    public ValueTask<HeadlessJsonResponse> PatchHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipMutationRequest, HeadlessJsonResponse>(RenderOperation.PatchHeadlessClip, request, ct);
    public ValueTask<HeadlessJsonResponse> DeleteHeadlessClipAsync(HeadlessClipMutationRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipMutationRequest, HeadlessJsonResponse>(RenderOperation.DeleteHeadlessClip, request, ct);
    public ValueTask<HeadlessJsonResponse> AddOrReplaceHeadlessEffectAsync(HeadlessClipMutationRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipMutationRequest, HeadlessJsonResponse>(RenderOperation.AddOrReplaceHeadlessEffect, request, ct);
    public ValueTask<HeadlessJsonResponse> RemoveHeadlessEffectAsync(RemoveHeadlessEffectRequest request, CancellationToken ct = default) => SendAsync<RemoveHeadlessEffectRequest, HeadlessJsonResponse>(RenderOperation.RemoveHeadlessEffect, request, ct);
    public ValueTask<HeadlessJsonResponse> AddOrReplaceHeadlessEffectProviderAsync(HeadlessClipMutationRequest request, CancellationToken ct = default) => SendAsync<HeadlessClipMutationRequest, HeadlessJsonResponse>(RenderOperation.AddOrReplaceHeadlessEffectProvider, request, ct);
    public ValueTask<HeadlessJsonResponse> RemoveHeadlessEffectProviderAsync(RemoveHeadlessEffectProviderRequest request, CancellationToken ct = default) => SendAsync<RemoveHeadlessEffectProviderRequest, HeadlessJsonResponse>(RenderOperation.RemoveHeadlessEffectProvider, request, ct);
    public ValueTask<HeadlessProjectSnapshot> SaveHeadlessProjectAsync(HeadlessSaveProjectRequest request, CancellationToken ct = default) => SendAsync<HeadlessSaveProjectRequest, HeadlessProjectSnapshot>(RenderOperation.SaveHeadlessProject, request, ct);
    public ValueTask<HeadlessJsonResponse> ApplyHeadlessProjectEditAsync(HeadlessProjectEditRequest request, CancellationToken ct = default) => SendAsync<HeadlessProjectEditRequest, HeadlessJsonResponse>(RenderOperation.ApplyHeadlessProjectEdit, request, ct);
    public ValueTask<EffectGroupSerializeResponse> SerializeEffectGroupAsync(EffectGroupSerializeRequest request, CancellationToken ct = default) => SendAsync<EffectGroupSerializeRequest, EffectGroupSerializeResponse>(RenderOperation.SerializeEffectGroup, request, ct);
    public ValueTask<ExternalSourcePathResponse> CreateExternalSourcePathAsync(ExternalSourcePathRequest request, CancellationToken ct = default) => SendAsync<ExternalSourcePathRequest, ExternalSourcePathResponse>(RenderOperation.CreateExternalSourcePath, request, ct);
    public ValueTask<ImportVectorFileResponse> ImportVectorFileAsync(ImportVectorFileRequest request, CancellationToken ct = default) => SendAsync<ImportVectorFileRequest, ImportVectorFileResponse>(RenderOperation.ImportVectorFile, request, ct);

    private async ValueTask<TResponse> SendAsync<TRequest, TResponse>(RenderOperation operation, TRequest request, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var response = await _transport.SendAsync(new RenderRequestEnvelope { RequestId = requestId, ClientId = ClientId, Operation = operation, Payload = RenderRpcSerializer.Serialize(request) }, cancellationToken).ConfigureAwait(false);
        bool unauthenticatedHttpResponse = response.RequestId == Guid.Empty && response.Error?.Code == RenderErrorCode.Unauthorized;
        if (response.RequestId != requestId && !unauthenticatedHttpResponse)
            throw new RenderRpcException(new RemoteError { Code = RenderErrorCode.BackendFailure, Message = "Render RPC response request ID mismatch." });
        if (response.Error?.Code == RenderErrorCode.Canceled)
            throw new OperationCanceledException(response.Error.Message, cancellationToken);
        response.Error?.ThrowAsException();
        return RenderRpcSerializer.Deserialize<TResponse>(response.Payload);
    }

    public async ValueTask DisposeAsync()
    {
        if (_transport is IRenderNotificationTransport notifications)
            notifications.DynamicPreviewClockReceived -= ReceiveDynamicPreviewClock;
        await _transport.DisposeAsync().ConfigureAwait(false);
        _dynamicPreviewClocks.Clear();
    }

    private sealed class ExternalSourceCallbackService(IExternalVideoSourceProvider? video, IExternalAudioSourceProvider? audio, IExternalMaskSourceProvider? mask) : IRenderService
    {
        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            try
            {
                byte[] payload = request.Operation switch
                {
                    RenderOperation.ExternalVideoSourceCreate when video is not null => RenderRpcSerializer.Serialize(await video.CreateAsync(RenderRpcSerializer.Deserialize<ExternalVideoSourceCreateRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                    RenderOperation.ExternalVideoSourceInitialize when video is not null => RenderRpcSerializer.Serialize(await video.InitializeAsync(RenderRpcSerializer.Deserialize<ExternalVideoSourceStateRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                    RenderOperation.ExternalVideoSourceReadFrame when video is not null => RenderRpcSerializer.Serialize(await video.ReadFrameAsync(RenderRpcSerializer.Deserialize<ExternalVideoSourceReadRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                    RenderOperation.ExternalVideoSourceRelease when video is not null => await ReleaseAsync(request, cancellationToken).ConfigureAwait(false),
                    RenderOperation.ExternalAudioSourceCreate when audio is not null => RenderRpcSerializer.Serialize(await audio.CreateAudioAsync(RenderRpcSerializer.Deserialize<ExternalAudioSourceCreateRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                    RenderOperation.ExternalAudioSourceInitialize when audio is not null => RenderRpcSerializer.Serialize(await audio.InitializeAudioAsync(RenderRpcSerializer.Deserialize<ExternalAudioSourceStateRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                    RenderOperation.ExternalAudioSourceReadSamples when audio is not null => await ReadSamplesAsync(request, cancellationToken).ConfigureAwait(false),
                    RenderOperation.ExternalAudioSourceRelease when audio is not null => await ReleaseAudioAsync(request, cancellationToken).ConfigureAwait(false),
                    RenderOperation.ExternalMaskSourceProcess when mask is not null => await ProcessMaskAsync(request, cancellationToken).ConfigureAwait(false),
                    _ => throw new NotSupportedException($"Render callback operation '{request.Operation}' is not supported."),
                };
                return new() { RequestId = request.RequestId, Payload = payload };
            }
            catch (OperationCanceledException ex)
            {
                return new() { RequestId = request.RequestId, Error = new(ex, RenderErrorCode.Canceled) };
            }
            catch (Exception ex)
            {
                return new() { RequestId = request.RequestId, Error = new(ex) };
            }
        }

        private async ValueTask<byte[]> ReleaseAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
        {
            await video!.ReleaseAsync(RenderRpcSerializer.Deserialize<ExternalVideoSourceStateRequest>(request.Payload), cancellationToken).ConfigureAwait(false);
            return RenderRpcSerializer.Serialize(new EmptyResponse());
        }

        private async ValueTask<byte[]> ReadSamplesAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
        {
            var read = RenderRpcSerializer.Deserialize<ExternalAudioSourceReadRequest>(request.Payload);
            read.Validate();
            var samples = await audio!.ReadSamplesAsync(read, cancellationToken).ConfigureAwait(false);
            samples.Validate();
            if (samples.SampleCount > read.Count) throw new InvalidDataException("External audio source returned too many samples.");
            return RenderRpcSerializer.Serialize(samples);
        }

        private async ValueTask<byte[]> ReleaseAudioAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
        {
            await audio!.ReleaseAudioAsync(RenderRpcSerializer.Deserialize<ExternalAudioSourceStateRequest>(request.Payload), cancellationToken).ConfigureAwait(false);
            return RenderRpcSerializer.Serialize(new EmptyResponse());
        }

        private async ValueTask<byte[]> ProcessMaskAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
        {
            var process = RenderRpcSerializer.Deserialize<ExternalMaskSourceProcessRequest>(request.Payload);
            process.Validate();
            if (!mask!.MaskSources.Any(x => x.SourceId == process.Source.SourceId))
                throw new UnauthorizedAccessException("Requested mask source is not in this provider's catalog.");
            var frame = await mask.ProcessMaskAsync(process, cancellationToken).ConfigureAwait(false);
            process.ValidateResult(frame);
            return RenderRpcSerializer.Serialize(frame);
        }
    }
}

public sealed class RenderRpcException : Exception
{
    public RenderRpcException(RemoteError error) : base(string.IsNullOrWhiteSpace(error.Details) ? error.Message : $"{error.Message}{Environment.NewLine}{error.Details}")
    {
        Error = error; 
        Data[nameof(RemoteError.Code)] = error.Code; 
        Data[nameof(RemoteError.Retryable)] = error.Retryable; 
        if (!string.IsNullOrWhiteSpace(error.Details)) Data[nameof(RemoteError.Details)] = error.Details;
    }
    public RemoteError Error { get; }
}

public sealed class RenderPipeException : IOException
{
    public RenderPipeException(string message) : base(message) { }
    public RenderPipeException(string message, Exception innerException) : base(message, innerException) { }
}

[DebuggerNonUserCode]
public static class RenderRpcSerializer
{
    public static byte[] Serialize<T>(T value) { using var stream = new MemoryStream(); Serializer.Serialize(stream, value); return stream.ToArray(); }
    public static T Deserialize<T>(byte[] payload) { using var stream = new MemoryStream(payload, writable: false); return Serializer.Deserialize<T>(stream); }
    public static T Clone<T>(T value) => Deserialize<T>(Serialize(value));
}
