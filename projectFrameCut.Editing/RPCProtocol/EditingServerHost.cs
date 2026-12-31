using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public sealed class EditingServerHost : IAsyncDisposable
{
    private readonly ProjectStateService _state;
    private readonly EditingSessionRegistry _sessions;
    private readonly EditingBackendService _gui;
    private readonly EditingBackendService _render;
    private readonly Lock _additionalGate = new();
    private readonly Dictionary<string, (CancellationTokenSource Lifetime, Task Listener)> _additional = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, IReadOnlyList<string>, System.IO.Pipes.NamedPipeServerStream>? _additionalPipeFactory;
    private readonly Func<string, System.IO.Pipes.NamedPipeServerStream>? _unauthorizedStaticIdPipeFactory;

    public EditingServerHost(string? root = null, string? userDataRoot = null, IEffectEditingRuntime? effects = null,
        ProjectOpenLock? hostLock = null, bool restrictedFiles = false, string? globalAssetsDatabasePath = null,
        Func<string, IReadOnlyList<string>, System.IO.Pipes.NamedPipeServerStream>? additionalPipeFactory = null,
        TimeSpan? disconnectLockGracePeriod = null,
        Func<string, System.IO.Pipes.NamedPipeServerStream>? unauthorizedStaticIdPipeFactory = null)
    {
        _additionalPipeFactory = additionalPipeFactory;
        _unauthorizedStaticIdPipeFactory = unauthorizedStaticIdPipeFactory;
        _sessions = new EditingSessionRegistry();
        var filePayloads = new FilePayloadProviderRegistry();
        var assets = new AssetLibraryService(userDataRoot, effects as IAssetMediaRuntime, globalAssetsDatabasePath, filePayloads);
        var templates = new TemplateLibraryService(userDataRoot);
        var textStyles = new TextStyleLibraryService(userDataRoot);
        var resources = new ProjectResourceService(userDataRoot, root);
        _state = new(root is null ? null : ProjectOpenLock.Canonicalize(root), assets, hostLock, restrictedFiles, _sessions, disconnectLockGracePeriod, resources);
        _gui = new(_state, assets, templates, textStyles, resources, readOnlyEndpoint: false, effects, filePayloads);
        _render = new(_state, assets, templates, textStyles, resources, readOnlyEndpoint: true, effectRuntime: null, filePayloads: filePayloads);
        _gui.ManageAdditionalPipe = ManageAdditionalPipeAsync;
    }

    public EditingClient ConnectGui(string clientId = "editing-gui")
        => new(new DirectRenderTransport(_gui, _gui), clientId);
    public EditingClient ConnectRender(string clientId = "editing-render")
        => new(new DirectRenderTransport(_render), clientId);

    public EditingClient ConnectSession(EditingSessionInfo session, string? clientId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var record = _sessions.TryGet(session.SessionId)
            ?? throw new KeyNotFoundException($"Editing session {session.SessionId} was not found.");
        var dispatcher = new SessionBoundDispatcher(_gui, _sessions, record);
        return new(new DirectRenderTransport(dispatcher, _gui), clientId ?? session.DisplayName);
    }

    public EditingClient ConnectSlave(string displayName = "editing-slave", Guid userId = default)
    {
        var record = _sessions.CreateSession(_sessions.DefaultOwner, EditingSessionRole.Slave, displayName, userId: userId);
        var dispatcher = new SessionBoundDispatcher(_gui, _sessions, record);
        return new(new DirectRenderTransport(dispatcher, _gui), record.DisplayName);
    }

    public (bool Accepted, Guid SessionId, int Role) AuthenticateBearerToken(string token, string? transportKind = null)
        => _sessions.AuthenticateBearerToken(token, transportKind);

    /// <summary>
    /// Full read/write editing dispatcher. Hosts the editing RPC endpoint.
    /// </summary>
    public IRpcDispatcher GuiDispatcher => _gui;

    /// <summary>
    /// Read-only editing dispatcher used by render backends to resolve project state.
    /// </summary>
    public IRpcDispatcher RenderDispatcher => _render;

    public async Task RunAsync(EditingPipeEndpoint gui, EditingPipeEndpoint render, string? parentPid,
        CancellationToken cancellationToken, Uri? http = null, string? httpToken = null, bool readOnlyRenderPipe = false)
    {
        if (gui.PipeName == render.PipeName || gui.Token == render.Token)
            throw new ArgumentException("Editing endpoints require distinct pipe names and tokens.");
        if (http is not null && (httpToken ?? gui.Token) == render.Token)
            throw new ArgumentException("The editing HTTP endpoint requires a write token.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        List<Task> listeners =
        [
            ListenAsync(gui, _gui, parentPid, lifetime.Token, stopOnDisconnect: !string.IsNullOrWhiteSpace(parentPid)),
            // The render worker endpoint is trusted (random token, local pipe).
            // It is also used by the render worker's HTTP server to forward the
            // editing endpoint, so it must accept the full editing surface.
            ListenAsync(render, readOnlyRenderPipe ? _render : _gui, parentPid, lifetime.Token)
        ];
        if (http is not null) listeners.Add(new HttpRpcServer(_gui, token => _sessions.AuthenticateBearerToken(token, "Http")).RunAsync(http, httpToken ?? gui.Token, lifetime.Token));
        try
        {
            var completed = await Task.WhenAny(listeners).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(listeners).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    public Task ListenForRenderAsync(EditingPipeEndpoint endpoint, CancellationToken ct)
        => ListenAsync(endpoint, _gui, null, ct);

    private Task ManageAdditionalPipeAsync(string token, bool revoke, IReadOnlyList<string> additionalSids,
        EditingSessionRegistry.SessionRecord? session, bool allowUnauthorizedStaticIdPipe, CancellationToken ct)
    {
        lock (_additionalGate)
        {
            if (revoke)
            {
                if (_additional.Remove(token, out var existing))
                {
                    existing.Lifetime.Cancel();
                    _ = Task.Run(async () =>
                    {
                        try { await existing.Listener.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Logger.Log(ex, "Stop revoked editing pipe listener"); }
                        finally { existing.Lifetime.Dispose(); }
                    });
                }
                return Task.CompletedTask;
            }
            if (_additional.ContainsKey(token)) return Task.CompletedTask;
            var lifetime = session is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(ct);
            var endpoint = new EditingPipeEndpoint(RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix, token);
            if (session is not null && string.IsNullOrEmpty(session.TransportKind))
                session.TransportKind = endpoint.UnixSocket ? "UnixSocket" : "NamedPipe";
            IRpcDispatcher dispatcher = session is null ? _gui : new SessionBoundDispatcher(_gui, _sessions, session);
            var unauthorizedFactory = _unauthorizedStaticIdPipeFactory;
            var listener = allowUnauthorizedStaticIdPipe && unauthorizedFactory is not null
                ? new EditingPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message)).ListenWithSidsAsync(
                    endpoint.PipeName, endpoint.Token, [], (name, _) => unauthorizedFactory(name),
                    lifetime.Token, singleConnection: false)
                : additionalSids.Count > 0 && _additionalPipeFactory is not null
                    ? new EditingPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message)).ListenWithSidsAsync(
                        endpoint.PipeName, endpoint.Token, additionalSids, _additionalPipeFactory, lifetime.Token)
                    : ListenAsync(endpoint, dispatcher, null, lifetime.Token);
            _additional.Add(token, (lifetime, listener));
            return Task.CompletedTask;
        }
    }

    private sealed class SessionBoundDispatcher(
        EditingBackendService backend,
        EditingSessionRegistry sessions,
        EditingSessionRegistry.SessionRecord session) : IRpcDispatcher, IRenderConnectionObserver, IRpcCallbackConnectionHost
    {
        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            if (session.Revoked)
                return new()
                {
                    RequestId = request.RequestId,
                    Error = new RemoteError { Code = RenderErrorCode.Unauthorized, Message = "The editing session has been revoked." },
                };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime.Token);
            request.AuthenticatedSessionId = session.SessionId;
            request.AuthenticatedRole = (int)session.Role;
            return await backend.DispatchAsync(request, linked.Token).ConfigureAwait(false);
        }

        public void Connected(string clientId) => sessions.MarkConnected(session.SessionId, clientId);

        public ValueTask DisconnectedAsync(Guid connectionId)
        {
            var graceCts = sessions.MarkDisconnected(session.SessionId);
            if (graceCts is not null)
                backend.ScheduleDisconnectGraceRollback(session.SessionId, graceCts);
            return ValueTask.CompletedTask;
        }

        public IDisposable Connect(string clientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback)
            => ((IRpcCallbackConnectionHost)backend).Connect(clientId, callback);
    }

    private sealed class EditingPipeRpcServer(IRpcDispatcher dispatcher, Action<Exception, string> log)
        : NamedPipeRpcServer(dispatcher, log)
    {
        public Task ListenWithSidsAsync(string pipeName, string token, IReadOnlyList<string> additionalSids,
            Func<string, IReadOnlyList<string>, System.IO.Pipes.NamedPipeServerStream> factory, CancellationToken cancellationToken,
            bool singleConnection = true)
            => RunListenerAsync(pipeName, token, dispatcher, cancellationToken,
                pipeFactory: (name, _) => factory(name, additionalSids), singleConnection: singleConnection);
    }

    private static Task ListenAsync(EditingPipeEndpoint endpoint, IRpcDispatcher dispatcher, string? parentPid, CancellationToken ct, bool stopOnDisconnect = false)
        => endpoint.UnixSocket
            ? new UnixSocketRenderServer(dispatcher).RunAsync(endpoint.PipeName, endpoint.Token, ct)
            : new NamedPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message))
                .ListenAsync(endpoint.PipeName, endpoint.Token, parentPid, ct, stopOnDisconnect);

    public async ValueTask DisposeAsync()
    {
        lock (_additionalGate)
        {
            foreach (var pipe in _additional.Values) pipe.Lifetime.Cancel();
        }
        foreach (var pipe in _additional.Values)
        {
            try { await pipe.Listener.ConfigureAwait(false); } catch (OperationCanceledException) { }
            pipe.Lifetime.Dispose();
        }
        _additional.Clear();
        await _state.Gate.WaitAsync().ConfigureAwait(false);
        try { _state.Close(); _state.ClearGlobalAssetUploads(); }
        finally { _state.Gate.Release(); }
    }
}
