using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime;
using System.Security.Cryptography;

namespace projectFrameCut.Render.RPCProtocol;

public sealed class NamedPipeRenderServer(
    IRenderService service,
    bool allowAdditionalPipes = false,
    string? requestDirectory = null,
    Func<string, bool, NamedPipeServerStream>? additionalPipeFactory = null,
    Func<bool>? externalPipeSingleConnection = null,
    Func<bool>? externalRpcAllowed = null,
    Func<bool>? externalSourcesAllowed = null,
    Func<string, string[], NamedPipeServerStream>? externalRequestPipeFactory = null)
    : NamedPipeRpcServer(service, (ex, message) => Log(ex, message))
{
    private readonly IRenderService _service = service ?? throw new ArgumentNullException(nameof(service));
    private readonly Func<bool> _externalRpcAllowed = externalRpcAllowed ?? (() => requestDirectory is null
        || ExternalRpcPipeSettings.Load(Path.GetDirectoryName(Path.GetFullPath(requestDirectory))!).AllowExternalRPC);
    private readonly Func<bool> _externalSourcesAllowed = externalSourcesAllowed ?? (() => requestDirectory is null
        || ExternalSourceSettings.Load(Path.GetDirectoryName(Path.GetFullPath(requestDirectory))!).AllowRpcSources);
    public bool AllowTestingBackendCrash { get; init; }

    public async Task RunAsync(string pipeName, string token, string? expectedParentPid = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName)) throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Pipe token is required.", nameof(token));

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parentMonitor = StartParentMonitor(expectedParentPid, lifetime);
        await using var additional = allowAdditionalPipes ? new AdditionalPipeHost(this, _service, lifetime.Token, requestDirectory, additionalPipeFactory, externalPipeSingleConnection, _externalRpcAllowed, _externalSourcesAllowed, AllowTestingBackendCrash, externalRequestPipeFactory) : null;
        try
        {
            await RunListenerAsync(pipeName, token, additional ?? _service, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            try { await parentMonitor.ConfigureAwait(false); } catch { }
        }
    }

    public async Task RunExternalAsync(string token, string? expectedParentPid = null, CancellationToken cancellationToken = default)
    {
        ExternalRpcPipeSettings.ThrowIfDisabled(_externalRpcAllowed());
        if (string.IsNullOrEmpty(token) || token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new ArgumentException("External RPC token must contain exactly 64 hexadecimal characters.", nameof(token));

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parentMonitor = StartParentMonitor(expectedParentPid, lifetime);
        var connections = new List<Task>();
        try
        {
            if (externalPipeSingleConnection?.Invoke() == true)
            {
                await RunListenerAsync(RenderProtocol.AdditionalPipePrefix + token, token, _service, lifetime.Token,
                    pipeFactory: additionalPipeFactory, externalRpcAllowed: _externalRpcAllowed).ConfigureAwait(false);
                return;
            }
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                ExternalRpcPipeSettings.ThrowIfDisabled(_externalRpcAllowed());
                var pipeName = RenderProtocol.AdditionalPipePrefix + token;
                var pipe = additionalPipeFactory is null
                    ? new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)
                    : additionalPipeFactory(pipeName, false);
                try
                {
                    await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                connections.Add(HandleConnectionAsync(pipe, token, _service, lifetime.Token, externalRpcAllowed: _externalRpcAllowed));
                for (var i = connections.Count - 1; i >= 0; i--)
                {
                    if (!connections[i].IsCompleted) continue;
                    await connections[i].ConfigureAwait(false);
                    connections.RemoveAt(i);
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(connections).ConfigureAwait(false); }
            finally { await parentMonitor.ConfigureAwait(false); }
        }
    }

    private sealed class AdditionalPipeHost(NamedPipeRenderServer server, IRenderService service, CancellationToken cancellationToken, string? requestDirectory, Func<string, bool, NamedPipeServerStream>? additionalPipeFactory, Func<bool>? externalPipeSingleConnection, Func<bool> externalRpcAllowed, Func<bool> externalSourcesAllowed, bool allowTestingBackendCrash, Func<string, string[], NamedPipeServerStream>? externalRequestPipeFactory) : IRenderService, IAsyncDisposable, IExternalRpcAuthorizationHost
    {
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        private readonly Lock _gate = new();
        private readonly List<Task> _listeners = [];
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _pipeLifetimes = new();
        private readonly ExternalRpcRequestBroker? _requests = requestDirectory is null ? null : new(requestDirectory, [], cancellationToken, externalRpcAllowed);
        private IReadOnlyDictionary<Guid, ExternalRpcClientAuthorization> _authorizations = new Dictionary<Guid, ExternalRpcClientAuthorization>();
        private bool _disposed;
        private readonly GuiProjectBroker _gui = new((service as RenderBackendService)?.Editing);

        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken ct = default)
        {
            if (request.Operation is RenderOperation.CreateAdditionalPipe or RenderOperation.CreateGuiProjectPipe
                or RenderOperation.ResolveExternalRpcRequest)
                ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
            if (request.ProtocolVersion < RenderProtocol.MinimumSupportedVersion || request.ProtocolVersion > RenderProtocol.CurrentVersion)
                throw new ArgumentException("Unsupported render protocol version.");
            if (allowTestingBackendCrash && request.Operation == RenderOperation.TestingBackendCrash)
            {
                Environment.FailFast("TestingBackendCrash requested.");
            }
            if (request.Operation == RenderOperation.ForceCollect)
            {
                Log($"ForceCollect requested.");
                var memBefore = GC.GetTotalMemory(false);
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                {
                    var origMode = GCSettings.LargeObjectHeapCompactionMode;
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GCSettings.LargeObjectHeapCompactionMode = origMode;
                }
                else
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                var memAfter = GC.GetTotalMemory(false);
                Log($"ForceCollect done. Memory before: {memBefore:N0} bytes, after: {memAfter:N0} bytes, reclaimed: {memBefore - memAfter:N0} bytes.");
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };

            }
            if (request.Operation is RenderOperation.RegisterGuiProject or RenderOperation.UnregisterGuiProject
                or RenderOperation.GetGuiProjectWork or RenderOperation.CompleteGuiProjectWork or RenderOperation.CreateGuiProjectPipe)
            {
                if (request.Operation == RenderOperation.CompleteGuiProjectWork)
                {
                    _gui.Complete(RenderRpcSerializer.Deserialize<GuiProjectResult>(request.Payload), request.ClientId);
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
                }
                var session = request.Operation == RenderOperation.CreateGuiProjectPipe
                    ? RenderRpcSerializer.Deserialize<CreateGuiProjectPipeRequest>(request.Payload)
                    : new CreateGuiProjectPipeRequest { SessionId = RenderRpcSerializer.Deserialize<GuiProjectSession>(request.Payload).SessionId };
                if (request.Operation == RenderOperation.RegisterGuiProject) _gui.Register(session.SessionId, request.ClientId);
                else _gui.CheckOwner(session.SessionId, request.ClientId);
                if (request.Operation == RenderOperation.UnregisterGuiProject) _gui.Unregister(session.SessionId, request.ClientId);
                if (request.Operation == RenderOperation.GetGuiProjectWork)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(await _gui.TakeAsync(session.SessionId, request.ClientId, ct).ConfigureAwait(false)) };
                if (request.Operation == RenderOperation.CreateGuiProjectPipe)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new CreateAdditionalPipeResponse { Token = await CreatePipeAsync(ct, session.SessionId, clientName: session.ClientName, isolated: session.Isolated, suppressConnectionNotification: session.SuppressConnectionNotification).ConfigureAwait(false) }) };
                return new()
                {
                    RequestId = request.RequestId,
                    Payload = request.Operation == RenderOperation.RegisterGuiProject
                    ? RenderRpcSerializer.Serialize(session) : RenderRpcSerializer.Serialize(new EmptyResponse())
                };
            }
            if (request.Operation is RenderOperation.GetExternalRpcRequest or RenderOperation.ResolveExternalRpcRequest)
            {
                if (request.ProtocolVersion < RenderProtocol.MinimumSupportedVersion || request.ProtocolVersion > RenderProtocol.CurrentVersion)
                    throw new ArgumentException("Unsupported render protocol version.");
                if (_requests is null) throw new NotSupportedException("External RPC requests are unavailable.");
                if (request.Operation == RenderOperation.GetExternalRpcRequest)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(await _requests.GetAsync(ct).ConfigureAwait(false)) };
                var decision = RenderRpcSerializer.Deserialize<ResolveExternalRpcRequest>(request.Payload);
                if (decision.Approved) _gui.CheckOwner(decision.GuiSessionId, request.ClientId);
                await _requests.ResolveAsync(decision,
                    (clientId, clientName, sids) => CreatePipeAsync(ct, decision.GuiSessionId, clientId, clientName, additionalSids: sids), RevokePipe, ct).ConfigureAwait(false);
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
            }
            if (request.Operation == RenderOperation.ListExternalVideoSourceClients)
            {
                var clients = ExternalVideoSourceRegistry.ListClients();
                foreach (var audio in ExternalAudioSourceRegistry.ListClients().Clients)
                {
                    var client = clients.Clients.FirstOrDefault(x => x.ClientId == audio.ClientId);
                    if (client is null) clients.Clients.Add(audio);
                    else client.AudioSources = audio.AudioSources;
                }
                foreach (var mask in ExternalMaskSourceRegistry.ListClients().Clients)
                {
                    var client = clients.Clients.FirstOrDefault(x => x.ClientId == mask.ClientId);
                    if (client is null) clients.Clients.Add(mask);
                    else client.MaskSources = mask.MaskSources;
                }
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(clients) };
            }
            if (request.Operation == RenderOperation.ManageExternalVideoSourceClient)
            {
                var manage = RenderRpcSerializer.Deserialize<ManageExternalVideoSourceClientRequest>(request.Payload);
                if (manage.Action == ExternalVideoSourceClientAction.Load
                    && !ExternalVideoSourceRegistry.ListClients().Clients.Any(x => x.ClientId == manage.ClientId)
                    && !ExternalAudioSourceRegistry.ListClients().Clients.Any(x => x.ClientId == manage.ClientId)
                    && !ExternalMaskSourceRegistry.ListClients().Clients.Any(x => x.ClientId == manage.ClientId))
                    throw new InvalidOperationException("The client must register sources before loading them.");
                await ExternalVideoSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(false);
                await ExternalAudioSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(false);
                await ExternalMaskSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(false);
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
            }
            if (request.Operation is RenderOperation.RegisterExternalVideoSources or RenderOperation.UnregisterExternalVideoSources or RenderOperation.ListExternalVideoSources)
            {
                if (request.Operation == RenderOperation.ListExternalVideoSources)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(ExternalVideoSourceRegistry.List()) };
                if (!Guid.TryParse(request.ClientId, out var clientId)) throw new UnauthorizedAccessException("External video source client ID is invalid.");
                if (request.Operation == RenderOperation.RegisterExternalVideoSources)
                    await ExternalVideoSourceRegistry.RegisterAsync(clientId, RenderRpcSerializer.Deserialize<RegisterExternalVideoSourcesRequest>(request.Payload), ct).ConfigureAwait(false);
                else await ExternalVideoSourceRegistry.UnregisterAsync(clientId, ct).ConfigureAwait(false);
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
            }
            if (request.Operation is RenderOperation.RegisterExternalAudioSources or RenderOperation.UnregisterExternalAudioSources or RenderOperation.ListExternalAudioSources)
            {
                if (request.Operation == RenderOperation.ListExternalAudioSources)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(ExternalAudioSourceRegistry.List()) };
                if (!Guid.TryParse(request.ClientId, out var clientId)) throw new UnauthorizedAccessException("External audio source client ID is invalid.");
                if (request.Operation == RenderOperation.RegisterExternalAudioSources)
                    await ExternalAudioSourceRegistry.RegisterAsync(clientId, RenderRpcSerializer.Deserialize<RegisterExternalAudioSourcesRequest>(request.Payload), ct).ConfigureAwait(false);
                else await ExternalAudioSourceRegistry.UnregisterAsync(clientId, ct).ConfigureAwait(false);
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
            }
            if (request.Operation is RenderOperation.RegisterExternalMaskSources or RenderOperation.UnregisterExternalMaskSources or RenderOperation.ListExternalMaskSources)
            {
                if (request.Operation == RenderOperation.ListExternalMaskSources)
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(ExternalMaskSourceRegistry.List()) };
                if (!Guid.TryParse(request.ClientId, out var clientId)) throw new UnauthorizedAccessException("External mask source client ID is invalid.");
                if (request.Operation == RenderOperation.RegisterExternalMaskSources)
                    await ExternalMaskSourceRegistry.RegisterAsync(clientId, RenderRpcSerializer.Deserialize<RegisterExternalMaskSourcesRequest>(request.Payload), ct).ConfigureAwait(false);
                else await ExternalMaskSourceRegistry.UnregisterAsync(clientId, ct).ConfigureAwait(false);
                return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new EmptyResponse()) };
            }
            if (request.Operation == RenderOperation.ExternalMaskSourceProcess)
                return new()
                {
                    RequestId = request.RequestId,
                    Payload = RenderRpcSerializer.Serialize(await ExternalMaskSourceRegistry.ProcessAsync(
                    RenderRpcSerializer.Deserialize<ExternalMaskSourceProcessRequest>(request.Payload), ct).ConfigureAwait(false))
                };
            if (request.Operation != RenderOperation.CreateAdditionalPipe)
            {
                var response = await service.DispatchAsync(request, ct).ConfigureAwait(false);
                if (request.Operation == RenderOperation.GetCapabilities && response.Error is null)
                {
                    var capabilities = RenderRpcSerializer.Deserialize<RenderCapabilities>(response.Payload);
                    if (allowTestingBackendCrash) capabilities.Operations.Add(nameof(RenderOperation.TestingBackendCrash));
                    if (externalRpcAllowed()) capabilities.Operations.Add(nameof(RenderOperation.CreateAdditionalPipe));
                    capabilities.Operations.Add(nameof(RenderOperation.RegisterGuiProject));
                    capabilities.Operations.Add(nameof(RenderOperation.ListExternalVideoSourceClients));
                    capabilities.Operations.Add(nameof(RenderOperation.ManageExternalVideoSourceClient));
                    if (_requests is not null && externalRpcAllowed())
                    {
                        capabilities.Operations.Add(nameof(RenderOperation.GetExternalRpcRequest));
                        capabilities.Operations.Add(nameof(RenderOperation.ResolveExternalRpcRequest));
                        capabilities.Operations.Add(nameof(RenderOperation.ListExternalVideoSources));
                        capabilities.Operations.Add(nameof(RenderOperation.ListExternalAudioSources));
                        capabilities.Operations.Add(nameof(RenderOperation.ListExternalMaskSources));
                        capabilities.Operations.Add(nameof(RenderOperation.ExternalMaskSourceProcess));
                    }
                    response.Payload = RenderRpcSerializer.Serialize(capabilities);
                }
                return response;
            }
            if (request.ProtocolVersion < RenderProtocol.MinimumSupportedVersion || request.ProtocolVersion > RenderProtocol.CurrentVersion)
                return new() { RequestId = request.RequestId, Error = new() { Code = RenderErrorCode.ProtocolMismatch, Message = "Unsupported render protocol version." } };

            _ = RenderRpcSerializer.Deserialize<EmptyRequest>(request.Payload);
            var createdToken = await CreatePipeAsync(ct).ConfigureAwait(false);
            return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(new CreateAdditionalPipeResponse { Token = createdToken }) };
        }

        private async Task<string> CreatePipeAsync(CancellationToken ct, Guid guiSessionId = default, Guid externalClientId = default, string clientName = "", bool isolated = false, string[]? additionalSids = null, bool suppressConnectionNotification = false)
        {
            ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
            if (additionalSids is { Length: > 0 } && externalRequestPipeFactory is null)
                throw new NotSupportedException("Additional RPC pipe SIDs are unavailable on this server.");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                _lifetime.Token.ThrowIfCancellationRequested();
                _listeners.Add(ListenAsync(token, ready, guiSessionId, externalClientId, clientName, isolated, additionalSids, suppressConnectionNotification));
            }
            try
            {
                await ready.Task.ConfigureAwait(false);
                ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
            }
            catch
            {
                RevokePipe(token);
                throw;
            }
            Log($"Created an additional render RPC pipe with {additionalSids?.Length ?? 0} extra SIDs.");
            return token;
        }

        private void RevokePipe(string token)
        {
            if (_pipeLifetimes.TryGetValue(token, out var lifetime))
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task ListenAsync(string token, TaskCompletionSource ready, Guid guiSessionId, Guid externalClientId, string clientName, bool isolated, string[]? additionalSids, bool suppressConnectionNotification)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token,
                guiSessionId == Guid.Empty ? CancellationToken.None : _gui.GetLifetime(guiSessionId));
            _pipeLifetimes[token] = lifetime;
            try
            {
                IRenderService pipeService = guiSessionId == Guid.Empty ? service : _gui.Bind(guiSessionId, suppressConnectionNotification, token);
                if (!string.IsNullOrWhiteSpace(clientName))
                    pipeService = new ExternalRpcMetadataPipeService(pipeService, clientName);
                if (externalClientId != Guid.Empty)
                    pipeService = new ExternalVideoSourcePipeService(this, pipeService, externalClientId, clientName);
                // Only the internal listener receives this management service.
                await server.RunListenerAsync(RenderProtocol.AdditionalPipePrefix + token, token, pipeService, lifetime.Token, ready,
                    externalClientId, additionalSids is { Length: > 0 } ? (name, _) => externalRequestPipeFactory!(name, additionalSids) : additionalPipeFactory,
                    isolated, externalPipeSingleConnection?.Invoke() ?? true, externalRpcAllowed).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log($"Additional render RPC listener stopped ({ex.GetType().Name}).", "error");
            }
            finally { _pipeLifetimes.TryRemove(token, out _); }
        }

        private sealed class ExternalVideoSourcePipeService(AdditionalPipeHost host, IRenderService inner, Guid clientId, string clientName) : IRenderService, IExternalVideoSourceConnectionHost, IRenderConnectionObserver
        {
            public void Connected(string connectedClientId) => (inner as IRenderConnectionObserver)?.Connected(connectedClientId);
            public ValueTask DisconnectedAsync(Guid connectionId) => (inner as IRenderConnectionObserver)?.DisconnectedAsync(connectionId) ?? ValueTask.CompletedTask;

            public IDisposable Connect(string connectedClientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback)
            {
                if (!string.Equals(connectedClientId, clientId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("External RPC client ID does not match its authorization.");
                return new ExternalSourceConnection(
                    ExternalVideoSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)),
                    ExternalAudioSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)),
                    ExternalMaskSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)));
            }

            public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            {
                if (request.Operation is RenderOperation.RegisterExternalVideoSources or RenderOperation.UnregisterExternalVideoSources
                    or RenderOperation.RegisterExternalAudioSources or RenderOperation.UnregisterExternalAudioSources
                    or RenderOperation.RegisterExternalMaskSources or RenderOperation.UnregisterExternalMaskSources
                    or RenderOperation.ListExternalMaskSources or RenderOperation.ExternalMaskSourceProcess)
                    return await host.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                var response = await inner.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                if (request.Operation == RenderOperation.GetCapabilities && response.Error is null)
                {
                    var capabilities = RenderRpcSerializer.Deserialize<RenderCapabilities>(response.Payload);
                    capabilities.Operations.Add(nameof(RenderOperation.RegisterExternalVideoSources));
                    capabilities.Operations.Add(nameof(RenderOperation.UnregisterExternalVideoSources));
                    capabilities.Operations.Add(nameof(RenderOperation.RegisterExternalAudioSources));
                    capabilities.Operations.Add(nameof(RenderOperation.UnregisterExternalAudioSources));
                    capabilities.Operations.Add(nameof(RenderOperation.RegisterExternalMaskSources));
                    capabilities.Operations.Add(nameof(RenderOperation.UnregisterExternalMaskSources));
                    capabilities.Operations.Add(nameof(RenderOperation.ListExternalMaskSources));
                    capabilities.Operations.Add(nameof(RenderOperation.ExternalMaskSourceProcess));
                    response.Payload = RenderRpcSerializer.Serialize(capabilities);
                }
                return response;
            }
        }

        private sealed class ExternalSourceConnection(IDisposable video, IDisposable audio, IDisposable mask) : IDisposable
        {
            public void Dispose()
            {
                try { mask.Dispose(); }
                finally
                {
                    try { audio.Dispose(); }
                    finally { video.Dispose(); }
                }
            }
        }

        private sealed class ExternalRpcMetadataPipeService(IRenderService inner, string clientName) : IRenderService, IRenderConnectionObserver
        {
            public void Connected(string _) => (inner as IRenderConnectionObserver)?.Connected(clientName);
            public ValueTask DisconnectedAsync(Guid connectionId) => (inner as IRenderConnectionObserver)?.DisconnectedAsync(connectionId) ?? ValueTask.CompletedTask;

            public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            {
                if (request.Operation == RenderOperation.InvokeGuiProject)
                {
                    var projectRequest = RenderRpcSerializer.Deserialize<GuiProjectRequest>(request.Payload);
                    projectRequest.ClientName = clientName;
                    request.Payload = RenderRpcSerializer.Serialize(projectRequest);
                }
                return inner.DispatchAsync(request, cancellationToken);
            }
        }

        void IExternalRpcAuthorizationHost.SetAuthorizations(IReadOnlyList<ExternalRpcClientAuthorization> authorizations)
        {
            var map = authorizations.ToDictionary(item => item.ClientId, item => item);
            Volatile.Write(ref _authorizations, map);
            _requests?.SetAuthorizations(authorizations);
        }

        private bool IsAuthorized(Guid clientId) =>
            externalRpcAllowed() && Volatile.Read(ref _authorizations).TryGetValue(clientId, out var authorization) && !authorization.Revoked;

        private bool AreExternalSourcesAllowed(Guid clientId) => IsAuthorized(clientId) && externalSourcesAllowed();

        public async ValueTask DisposeAsync()
        {
            Task[] listeners;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                listeners = _listeners.ToArray();
            }
            _gui.Dispose();
            _lifetime.Cancel();
            if (_requests is not null) await _requests.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(listeners).ConfigureAwait(false);
            _lifetime.Dispose();
            Log("Closed additional render RPC pipes.");
        }
    }

}
