using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Rpc;

/// <summary>
/// Render RPC transport over a filesystem-backed Unix domain socket. The wire
/// format intentionally matches the named-pipe transport so Android workers do
/// not need a second RPC protocol.
/// </summary>
public sealed class UnixSocketRenderClientTransport : IRenderNotificationTransport
{
    private readonly EndPoint _endpoint;
    private readonly string _token;
    private readonly string _clientId;
    private readonly IReadOnlyList<ExternalRpcClientAuthorization> _persistentAuthorizations;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<RenderResponseEnvelope>> _pending = new();
    private Socket? _socket;
    private NetworkStream? _stream;
    private Task? _readerTask;
    private Exception? _connectionError;
    private int _disposed;
    public event Action<DynamicPreviewClock>? DynamicPreviewClockReceived;

    public UnixSocketRenderClientTransport(string socketPath, string token, string clientId, IReadOnlyList<ExternalRpcClientAuthorization>? persistentAuthorizations = null)
        : this(new UnixDomainSocketEndPoint(Path.GetFullPath(socketPath)), token, clientId, persistentAuthorizations) { }

    public UnixSocketRenderClientTransport(int port, string token, string clientId, IReadOnlyList<ExternalRpcClientAuthorization>? persistentAuthorizations = null)
        : this(new IPEndPoint(IPAddress.Loopback, port), token, clientId, persistentAuthorizations) { }

    private UnixSocketRenderClientTransport(EndPoint endpoint, string token, string clientId, IReadOnlyList<ExternalRpcClientAuthorization>? persistentAuthorizations)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Socket token is required.", nameof(token));
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("Client ID is required.", nameof(clientId));
        _endpoint = endpoint;
        _token = token;
        _clientId = clientId;
        _persistentAuthorizations = persistentAuthorizations ?? [];
    }

    public Task Disconnected => _readerTask ?? Task.CompletedTask;

    public async ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<RenderResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(request.RequestId, completion))
            throw new RenderPipeException($"Duplicate render request ID '{request.RequestId}'.");

        try
        {
            var payload = RenderRpcSerializer.Serialize(request);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Once the frame prefix is written, finish the payload even if the caller stops
                // waiting. A partial frame would corrupt the shared stream for the next request.
                cancellationToken.ThrowIfCancellationRequested();
                var stream = _stream ?? throw new RenderPipeException("Render worker socket is not connected.");
                await RenderPipeFrame.WriteAsync(stream, payload, CancellationToken.None).ConfigureAwait(false);
            }
            finally { _writeGate.Release(); }

            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(request.RequestId, out _);
            throw;
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_socket?.Connected == true && _stream is not null) return;
        if (_connectionError is not null) throw new RenderPipeException("Render worker connection failed.", _connectionError);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_socket?.Connected == true && _stream is not null) return;
            var socket = new Socket(_endpoint.AddressFamily, SocketType.Stream,
                _endpoint is IPEndPoint ? ProtocolType.Tcp : ProtocolType.Unspecified);
            try
            {
                if (_endpoint is IPEndPoint) socket.NoDelay = true;
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                await socket.ConnectAsync(_endpoint, connectTimeout.Token).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                if (_endpoint is IPEndPoint)
                    await LoopbackRpcAuthentication.AuthenticateAsync(stream, Convert.FromHexString(_token), initiator: true, connectTimeout.Token)
                        .ConfigureAwait(false);
                var handshake = new RenderPipeHandshake
                {
                    ClientId = _clientId,
                    Token = _token,
                    PersistentAuthorizations = _persistentAuthorizations.ToList(),
                };
                await RenderPipeFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(handshake), cancellationToken).ConfigureAwait(false);
                var responseBytes = await RenderPipeFrame.ReadAsync(stream, cancellationToken).ConfigureAwait(false)
                    ?? throw new RenderPipeException("Render worker closed the socket during handshake.");
                var response = RenderRpcSerializer.Deserialize<RenderPipeHandshake>(responseBytes);
                if (!response.Accepted)
                    throw new RenderPipeException(string.IsNullOrWhiteSpace(response.Error) ? "Render worker rejected the handshake." : response.Error);
                if (response.ProtocolVersion != RenderProtocol.PipeProtocolVersion)
                    throw new RenderPipeException($"Render socket protocol mismatch: server={response.ProtocolVersion}, client={RenderProtocol.PipeProtocolVersion}.");

                _socket = socket;
                _stream = stream;
                _readerTask = Task.Run(() => ReadResponsesAsync(stream));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        finally { _connectGate.Release(); }
    }

    private async Task ReadResponsesAsync(NetworkStream stream)
    {
        Exception? failure = null;
        try
        {
            while (_socket?.Connected == true)
            {
                var bytes = await RenderPipeFrame.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false);
                if (bytes is null) break;
                var response = RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(bytes);
                if (response.DynamicPreviewClock is { } clock)
                {
                    DynamicPreviewClockReceived?.Invoke(clock);
                    continue;
                }
                if (_pending.TryRemove(response.RequestId, out var completion)) completion.TrySetResult(response);
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _connectionError = failure ?? new EndOfStreamException("Render worker closed the socket.");
            foreach (var pending in _pending.Values)
                pending.TrySetException(new RenderPipeException("Render worker disconnected.", _connectionError));
            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stream?.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
        if (_readerTask is not null)
        {
            try { await _readerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _connectGate.Dispose();
        _writeGate.Dispose();
    }
}

public sealed class UnixSocketRenderServer(IRpcDispatcher service)
{
    private readonly IRpcDispatcher _service = service ?? throw new ArgumentNullException(nameof(service));

    public async Task RunAsync(string socketPath, string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(socketPath)) throw new ArgumentException("Socket path is required.", nameof(socketPath));
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Socket token is required.", nameof(token));
        socketPath = Path.GetFullPath(socketPath);
        Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
        TryDeleteSocket(socketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(4);
        try { await ListenAsync(listener, token, cancellationToken).ConfigureAwait(false); }
        finally { TryDeleteSocket(socketPath); }
    }

    public async Task RunLoopbackAsync(string token, Action<int> ready, CancellationToken cancellationToken = default)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        ready(((IPEndPoint)listener.LocalEndPoint!).Port);
        await ListenAsync(listener, token, cancellationToken).ConfigureAwait(false);
    }

    private async Task ListenAsync(Socket listener, string token, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var socket = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: true);
            var loopback = listener.AddressFamily == AddressFamily.InterNetwork;
            if (loopback) socket.NoDelay = true;
            try { await RunConnectionAsync(stream, token, cancellationToken, loopback).ConfigureAwait(false); }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (InvalidDataException) when (loopback) { }
            catch (UnauthorizedAccessException) when (loopback) { }
            catch (ProtoBuf.ProtoException) when (loopback) { }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    private async Task RunConnectionAsync(Stream stream, string token, CancellationToken cancellationToken, bool loopback)
    {
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        if (loopback)
            await LoopbackRpcAuthentication.AuthenticateAsync(stream, Convert.FromHexString(token), initiator: false, handshakeTimeout.Token)
                .ConfigureAwait(false);
        var handshakeBytes = await RenderPipeFrame.ReadAsync(stream, handshakeTimeout.Token,
            loopback ? 64 * 1024 : RenderProtocol.MaxPipeFrameBytes).ConfigureAwait(false)
            ?? throw new RenderPipeException("Render client closed the socket during handshake.");
        var handshake = RenderRpcSerializer.Deserialize<RenderPipeHandshake>(handshakeBytes);
        var accepted = handshake.ProtocolVersion == RenderProtocol.PipeProtocolVersion
            && string.Equals(handshake.Token, token, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(handshake.ClientId);
        var response = new RenderPipeHandshake
        {
            ProtocolVersion = RenderProtocol.PipeProtocolVersion,
            ClientId = handshake.ClientId,
            Accepted = accepted,
            Error = accepted ? string.Empty : "Render socket handshake was rejected.",
            Capabilities = accepted ? new RenderCapabilities
            {
                ProtocolVersion = RenderProtocol.CurrentVersion,
                MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
            } : null,
        };
        await RenderPipeFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(response), cancellationToken).ConfigureAwait(false);
        if (!accepted) return;
        if (_service is IExternalRpcAuthorizationHost authorizationHost)
            authorizationHost.SetAuthorizations(handshake.PersistentAuthorizations);

        using var connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var writeGate = new SemaphoreSlim(1, 1);
        var requests = new List<Task>();
        try
        {
            while (!connectionCancellation.IsCancellationRequested)
            {
                var bytes = await RenderPipeFrame.ReadAsync(stream, connectionCancellation.Token).ConfigureAwait(false);
                if (bytes is null) break;
                var request = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(bytes);
                requests.Add(DispatchAndWriteAsync(stream, writeGate, request, connectionCancellation.Token));
                requests.RemoveAll(static task => task.IsCompleted);
            }
        }
        finally
        {
            connectionCancellation.Cancel();
            try { await Task.WhenAll(requests).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task DispatchAndWriteAsync(Stream stream, SemaphoreSlim writeGate, RenderRequestEnvelope request, CancellationToken cancellationToken)
    {
        using var notifications = RenderRpcNotifications.UseDynamicPreviewClockSender(async (clock, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            await writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await RenderPipeFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(new RenderResponseEnvelope
                {
                    DynamicPreviewClock = clock,
                }), CancellationToken.None).ConfigureAwait(false);
            }
            finally { writeGate.Release(); }
        });
        RenderResponseEnvelope response;
        try { response = await _service.DispatchAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException ex)
        {
            response = new RenderResponseEnvelope
            {
                RequestId = request.RequestId,
                Error = new RemoteError(ex, RenderErrorCode.Canceled, customMessage: "Render request was canceled."),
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

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await RenderPipeFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(response), cancellationToken).ConfigureAwait(false); }
        finally { writeGate.Release(); }
    }

    private static void TryDeleteSocket(string socketPath)
    {
        try { if (File.Exists(socketPath)) File.Delete(socketPath); } catch { }
    }
}
