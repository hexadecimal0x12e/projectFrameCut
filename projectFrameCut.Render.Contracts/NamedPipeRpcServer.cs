using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Rpc;

public class NamedPipeRpcServer(IRpcDispatcher dispatcher, Action<Exception, string>? log = null)
{
    public async Task ListenAsync(string pipeName, string token, string? expectedParentPid = null,
        CancellationToken cancellationToken = default, bool stopOnDisconnect = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parent = StartParentMonitor(expectedParentPid, lifetime);
        try
        {
            await RunListenerAsync(pipeName, token, dispatcher, lifetime.Token, singleConnection: stopOnDisconnect).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            await parent.ConfigureAwait(false);
        }
    }

    public async Task ListenConcurrentAsync(string pipeName, string token, string? expectedParentPid = null,
        int acceptors = 4, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parent = StartParentMonitor(expectedParentPid, lifetime);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Math.Max(1, acceptors)).Select(i => Task.Run(async () =>
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 254,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    try
                    {
                        await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        if (!lifetime.IsCancellationRequested) log?.Invoke(ex, "Daemon pipe acceptor failed");
                        continue;
                    }
                    // Hand the accepted pipe to a connection task and immediately post the next
                    // waiter; long-running requests must not starve new clients.
                    _ = Task.Run(() => HandleConnectionAsync(pipe, token, dispatcher, lifetime.Token));
                }
            }))).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            await parent.ConfigureAwait(false);
        }
    }

    protected async Task RunListenerAsync(string pipeName, string token, IRpcDispatcher service, CancellationToken cancellationToken, TaskCompletionSource? ready = null, Guid expectedExternalClientId = default, Func<string, bool, NamedPipeServerStream>? pipeFactory = null, bool isolated = false, bool singleConnection = true, Func<bool>? externalRpcAllowed = null)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed?.Invoke() ?? true);
                await using var pipe = pipeFactory is null
                    ? new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)
                    : pipeFactory(pipeName, isolated);
                var waiting = pipe.WaitForConnectionAsync(cancellationToken);
                ready?.TrySetResult();
                await waiting.ConfigureAwait(false);
                if (await HandleConnectionAsync(pipe, token, service, cancellationToken, expectedExternalClientId, externalRpcAllowed).ConfigureAwait(false) && singleConnection) break;
            }
        }
        catch (Exception ex)
        {
            ready?.TrySetException(ex is UnauthorizedAccessException ? ex : new RenderPipeException($"Render pipe listener failed ({ex.GetType().Name})."));
            throw;
        }
    }

    protected async Task<bool> HandleConnectionAsync(NamedPipeServerStream pipe, string token, IRpcDispatcher service, CancellationToken cancellationToken, Guid expectedExternalClientId = default, Func<bool>? externalRpcAllowed = null)
    {
        await using var connection = pipe;
        using var closeOnCancel = cancellationToken.Register(() => pipe.Dispose());
        var connected = false;
        var connectionId = Guid.NewGuid();
        try
        {
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var handshakeBytes = await RenderPipeFrame.ReadAsync(pipe, handshakeTimeout.Token).ConfigureAwait(false)
                ?? throw new RenderPipeException("Render client closed the pipe during handshake.");
            var handshake = RenderRpcSerializer.Deserialize<RenderPipeHandshake>(handshakeBytes);
            var allowed = externalRpcAllowed?.Invoke() ?? true;
            var accepted = allowed && handshake.ProtocolVersion == RenderProtocol.PipeProtocolVersion
                && string.Equals(handshake.Token, token, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(handshake.ClientId)
                && (expectedExternalClientId == Guid.Empty || string.Equals(handshake.ClientId, expectedExternalClientId.ToString("D"), StringComparison.OrdinalIgnoreCase));
            var handshakeResponse = new RenderPipeHandshake
            {
                ProtocolVersion = RenderProtocol.PipeProtocolVersion,
                ClientId = handshake.ClientId,
                Accepted = accepted,
                Error = !allowed ? ExternalRpcPipeSettings.DisabledMessage : accepted ? string.Empty : "Render pipe handshake was rejected.",
                Capabilities = accepted ? new RenderCapabilities
                {
                    ProtocolVersion = RenderProtocol.CurrentVersion,
                    MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
                } : null,
            };
            await RenderPipeFrame.WriteAsync(pipe, RenderRpcSerializer.Serialize(handshakeResponse), handshakeTimeout.Token).ConfigureAwait(false);
            if (!accepted) return false;
            connected = true;
            if (service is IExternalRpcAuthorizationHost authorizationHost)
                authorizationHost.SetAuthorizations(handshake.PersistentAuthorizations);
            if (service is IRenderConnectionObserver observer) observer.Connected(handshake.ClientId);

            using var connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var writeGate = new SemaphoreSlim(1, 1);
            var callbacks = new ConnectionCallbacks(pipe, writeGate, connectionCancellation.Token);
            var externalConnection = service is IExternalVideoSourceConnectionHost host
                ? host.Connect(handshake.ClientId, callbacks.InvokeAsync)
                : null;
            var capabilityConnection = service is IRpcCallbackConnectionHost capabilityHost
                ? capabilityHost.Connect(handshake.ClientId, callbacks.InvokeAsync)
                : null;
            var requests = new List<Task>();
            var requestCancellations = new ConcurrentDictionary<Guid, CancellationTokenSource>();
            try
            {
                while (pipe.IsConnected && !connectionCancellation.IsCancellationRequested)
                {
                    var bytes = await RenderPipeFrame.ReadAsync(pipe, connectionCancellation.Token).ConfigureAwait(false);
                    if (bytes is null) break;
                    var request = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(bytes);
                    request.ClientId = handshake.ClientId;
                    request.ConnectionId = connectionId;
                    if (externalRpcAllowed?.Invoke() == false)
                    {
                        await DispatchAndWriteAsync(service, pipe, writeGate, request, connectionCancellation.Token,
                            connectionCancellation.Token, externalRpcAllowed).ConfigureAwait(false);
                        break;
                    }
                    if (request.CancelRequestId != Guid.Empty)
                    {
                        if (requestCancellations.TryGetValue(request.CancelRequestId, out var pending))
                        {
                            try { pending.Cancel(); } catch (ObjectDisposedException) { }
                            catch (Exception ex) { log?.Invoke(ex, $"Cancel RPC request {request.CancelRequestId}"); }
                        }
                        continue;
                    }
                    if (request.Operation is RenderOperation.CompleteExternalVideoSourceCallback or RenderOperation.CompleteRpcCallback)
                    {
                        callbacks.Complete(RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(request.Payload));
                        continue;
                    }
                    var requestCts = CancellationTokenSource.CreateLinkedTokenSource(connectionCancellation.Token);
                    if (!requestCancellations.TryAdd(request.RequestId, requestCts))
                    {
                        requestCts.Dispose();
                        throw new RenderPipeException("Duplicate render request ID.");
                    }
                    requests.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await DispatchAndWriteAsync(service, pipe, writeGate, request, requestCts.Token, connectionCancellation.Token, externalRpcAllowed).ConfigureAwait(false);
                        }
                        finally
                        {
                            requestCancellations.TryRemove(request.RequestId, out _);
                            requestCts.Dispose();
                        }
                    }));
                    requests.RemoveAll(static task => task.IsCompleted);
                }
            }
            finally
            {
                connectionCancellation.Cancel();
                capabilityConnection?.Dispose();
                externalConnection?.Dispose();
                callbacks.Dispose();
                pipe.Dispose();
                try { await Task.WhenAll(requests).ConfigureAwait(false); }
                finally
                {
                    writeGate.Dispose();
                    if (service is IRenderConnectionObserver connectionObserver)
                        await connectionObserver.DisconnectedAsync(connectionId).ConfigureAwait(false);
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            log?.Invoke(ex, "RPC pipe connection failed");
        }
        return connected;
    }

    protected interface IExternalVideoSourceConnectionHost
    {
        IDisposable Connect(string clientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback);
    }

    private sealed class ConnectionCallbacks(NamedPipeServerStream pipe, SemaphoreSlim writeGate, CancellationToken lifetime) : IDisposable
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<RenderResponseEnvelope>> _pending = new();

        public async ValueTask<RenderResponseEnvelope> InvokeAsync(RenderRequestEnvelope request, CancellationToken ct)
        {
            var completion = new TaskCompletionSource<RenderResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(request.RequestId, completion)) throw new RenderPipeException($"Duplicate external video source callback ID '{request.RequestId}'.");
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
                await writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    await RenderPipeFrame.WriteAsync(pipe, RenderRpcSerializer.Serialize(new RenderResponseEnvelope
                    {
                        RequestId = Guid.Empty,
                        CallbackRequest = request,
                    }), CancellationToken.None).ConfigureAwait(false);
                }
                finally { writeGate.Release(); }
                return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            finally { _pending.TryRemove(request.RequestId, out _); }
        }

        public void Complete(RenderResponseEnvelope response)
        {
            if (_pending.TryRemove(response.RequestId, out var completion)) completion.TrySetResult(response);

        }

        public void Dispose()
        {
            var error = new RenderPipeException("RPC capability client disconnected.");
            foreach (var completion in _pending.Values) completion.TrySetException(error);
            _pending.Clear();
        }
    }

    private static async Task DispatchAndWriteAsync(IRpcDispatcher service, NamedPipeServerStream pipe, SemaphoreSlim writeGate, RenderRequestEnvelope request, CancellationToken cancellationToken, CancellationToken connectionToken, Func<bool>? externalRpcAllowed = null)
    {
        using var notifications = RenderRpcNotifications.UseDynamicPreviewClockSender(async (clock, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, connectionToken);
            await writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await RenderPipeFrame.WriteAsync(pipe, RenderRpcSerializer.Serialize(new RenderResponseEnvelope
                {
                    DynamicPreviewClock = clock,
                }), CancellationToken.None).ConfigureAwait(false);
            }
            finally { writeGate.Release(); }
        });
        RenderResponseEnvelope response;
        try
        {
            ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed?.Invoke() ?? true);
            response = await service.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (OperationCanceledException ex)
        {
            response = new RenderResponseEnvelope
            {
                RequestId = request.RequestId,
                Error = new RemoteError(ex, RenderErrorCode.Canceled, customMessage: "Render request was canceled."),
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            response = new RenderResponseEnvelope
            {
                RequestId = request.RequestId,
                Error = new RemoteError(ex, RenderErrorCode.Unauthorized),
            };
        }
        catch (Exception ex)
        {
            response = new RenderResponseEnvelope
            {
                RequestId = request.RequestId,
                Error = new RemoteError(ex),
            };
        }

        if (cancellationToken.IsCancellationRequested) return;
        try
        {
            await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await RenderPipeFrame.WriteAsync(pipe, RenderRpcSerializer.Serialize(response), CancellationToken.None).ConfigureAwait(false); }
            finally { writeGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { pipe.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    protected static Task StartParentMonitor(string? parentPid, CancellationTokenSource cancellation)
    {
        if (!int.TryParse(parentPid, out var pid) || pid <= 0) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try
            {
                using var parent = System.Diagnostics.Process.GetProcessById(pid);
                await parent.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
            }
            catch { }
            if (!cancellation.IsCancellationRequested) cancellation.Cancel();
        });
    }
}

public interface IExternalRpcAuthorizationHost
{
    void SetAuthorizations(IReadOnlyList<ExternalRpcClientAuthorization> authorizations);
}

public interface IRenderConnectionObserver
{
    void Connected(string clientId);
    ValueTask DisconnectedAsync(Guid connectionId) => ValueTask.CompletedTask;
}
