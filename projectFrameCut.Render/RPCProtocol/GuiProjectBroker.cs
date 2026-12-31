using projectFrameCut.Editing;
using projectFrameCut.Rpc;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Render.RPCProtocol;

public sealed class GuiProjectBroker(EditingStateClient? editing = null) : IDisposable
{
    private sealed class Session(string owner)
    {
        public string Owner { get; } = owner;
        public Channel<GuiProjectWork> Queue { get; } = Channel.CreateBounded<GuiProjectWork>(128);
        public ConcurrentDictionary<Guid, TaskCompletionSource<GuiProjectResult>> Pending { get; } = new();
        public CancellationTokenSource Lifetime { get; } = new();
        public ConcurrentDictionary<Guid, (Guid ConnectionId, GuiProjectResult Result)> Progress { get; } = new();
        public int ActiveConnectionCount;
    }

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly EditingStateClient? _editing = editing;

    public void Register(Guid id, string owner)
    {
        if (id == Guid.Empty || !_sessions.TryAdd(id, new(owner)))
            throw new ArgumentException("Invalid or duplicate GUI session.");
    }

    public void CheckOwner(Guid id, string owner)
    {
        if (Get(id).Owner != owner) throw new UnauthorizedAccessException("GUI session belongs to another client.");
    }

    private Session Get(Guid id) => _sessions.TryGetValue(id, out var session)
        ? session : throw new InvalidOperationException("The GUI project session is closed or unavailable.");

    public CancellationToken GetLifetime(Guid id) => Get(id).Lifetime.Token;

    public void Unregister(Guid id, string owner)
    {
        CheckOwner(id, owner);
        if (_sessions.TryRemove(id, out var session)) Close(session);
    }

    private static void Close(Session session)
    {
        session.Lifetime.Cancel();
        session.Queue.Writer.TryComplete();
        foreach (var completion in session.Pending.Values)
            completion.TrySetException(new InvalidOperationException("The GUI project session was closed."));
        session.Pending.Clear();
        session.Progress.Clear();
    }

    public async Task<GuiProjectResult> InvokeAsync(Guid id, GuiProjectRequest request, CancellationToken ct, Guid connectionId = default,
        Guid editingSessionId = default, int editingSessionRole = 0)
    {
        var session = Get(id);
        if (!Enum.IsDefined(request.Operation) || request.RequestId == Guid.Empty || request.TimeoutSeconds is < 1 or > 3600
            || request.ParametersJson is null || request.ParametersJson.Length > 1024 * 1024
            || request.ChangeReason is null || request.ChangeReason.Length > 512 || request.ClientName is null || request.ClientName.Length > 128)
            throw new ArgumentException("Invalid GUI project request.");
        if (request.Operation == GuiProjectOperation.GetRequestProgress)
        {
            using var json = JsonDocument.Parse(request.ParametersJson);
            var target = json.RootElement.GetProperty("RequestId").GetGuid();
            if (session.Progress.TryGetValue(target, out var progress) && progress.ConnectionId == connectionId)
                return new() { SessionId = id, RequestId = request.RequestId, IsProgress = true,
                    PercentComplete = progress.Result.PercentComplete, SecondsRemaining = progress.Result.SecondsRemaining };
            return new() { SessionId = id, RequestId = request.RequestId };
        }
        var completion = new TaskCompletionSource<GuiProjectResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!session.Pending.TryAdd(request.RequestId, completion)) throw new ArgumentException("Duplicate GUI request.");
        if (request.Operation == GuiProjectOperation.ExportFrameSequence)
            session.Progress[request.RequestId] = (connectionId, new() { IsProgress = true });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        try
        {
            await session.Queue.Writer.WriteAsync(new()
            {
                SessionId = id,
                Request = request,
                ConnectionId = connectionId,
                EditingSessionId = editingSessionId,
                EditingSessionRole = editingSessionRole,
            }, timeout.Token).ConfigureAwait(false);
            return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        { throw new InvalidOperationException("The GUI project session was closed."); }
        finally
        {
            session.Pending.TryRemove(request.RequestId, out _);
            session.Progress.TryRemove(request.RequestId, out _);
        }
    }

    public async Task<GuiProjectWork> TakeAsync(Guid id, string owner, CancellationToken ct)
    {
        CheckOwner(id, owner);
        var session = Get(id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (true)
            {
                var work = await session.Queue.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (work.Request is null || session.Pending.ContainsKey(work.Request.RequestId))
                {
                    work.ActiveConnectionCount = Volatile.Read(ref session.ActiveConnectionCount);
                    return work;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !session.Lifetime.IsCancellationRequested)
        { return new() { SessionId = id, ActiveConnectionCount = Volatile.Read(ref session.ActiveConnectionCount) }; }
    }

    public void Complete(GuiProjectResult result, string owner)
    {
        CheckOwner(result.SessionId, owner);
        var session = Get(result.SessionId);
        if (result.IsProgress)
        {
            if (session.Progress.TryGetValue(result.RequestId, out var progress))
                session.Progress.TryUpdate(result.RequestId, (progress.ConnectionId, result), progress);
            return;
        }
        if (session.Pending.TryGetValue(result.RequestId, out var completion)) completion.TrySetResult(result);
    }

    public void NotifyConnected(Guid id, string clientName, string pipeToken = "")
    {
        var session = Get(id);
        Interlocked.Increment(ref session.ActiveConnectionCount);
        session.Queue.Writer.TryWrite(new() { SessionId = id, ConnectedClientName = clientName, ConnectionPipeToken = pipeToken });
    }

    public IRenderService Bind(Guid id) => Bind(id, false);

    public IRenderService Bind(Guid id, bool suppressConnectionNotification) => new BoundService(this, id, suppressConnectionNotification);

    public IRenderService Bind(Guid id, bool suppressConnectionNotification, string pipeToken) => new BoundService(this, id, suppressConnectionNotification, pipeToken);

    public IRenderService Bind(Guid id, bool suppressConnectionNotification, string pipeToken, Guid editingSessionId, int editingSessionRole)
        => new BoundService(this, id, suppressConnectionNotification, pipeToken, editingSessionId, editingSessionRole);

    private sealed class BoundService(GuiProjectBroker broker, Guid id, bool suppressConnectionNotification, string pipeToken = "",
        Guid editingSessionId = default, int editingSessionRole = 0) : IRenderService, IRenderConnectionObserver
    {
        public void Connected(string clientId) => broker.NotifyConnected(id, suppressConnectionNotification ? string.Empty : clientId, pipeToken);
        public async ValueTask DisconnectedAsync(Guid connectionId)
        {
            if (!broker._sessions.TryGetValue(id, out var session)) return;
            Interlocked.Decrement(ref session.ActiveConnectionCount);
            try
            {
                await session.Queue.Writer.WriteAsync(new() { SessionId = id, DisconnectedConnectionId = connectionId, ConnectionPipeToken = pipeToken }, session.Lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested) { }
            catch (ChannelClosedException) { }
        }

        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            broker.Get(id);
            if (request.ProtocolVersion < RenderProtocol.MinimumSupportedVersion || request.ProtocolVersion > RenderProtocol.CurrentVersion)
                throw new ArgumentException("Unsupported RPC version.");
            if (request.Operation is RenderOperation.GetProjectHistory or RenderOperation.UndoProjectHistory
                or RenderOperation.RedoProjectHistory or RenderOperation.RestoreProjectHistory)
                return await DispatchHistoryAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] payload = request.Operation switch
            {
                RenderOperation.GetCapabilities => RenderRpcSerializer.Serialize(new RenderCapabilities
                {
                    ProtocolVersion = RenderProtocol.CurrentVersion, MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
                    Operations = [nameof(RenderOperation.GetGuiProjectSession), nameof(RenderOperation.InvokeGuiProject),
                        nameof(RenderOperation.GetProjectHistory), nameof(RenderOperation.UndoProjectHistory),
                        nameof(RenderOperation.RedoProjectHistory), nameof(RenderOperation.RestoreProjectHistory)],
                }),
                RenderOperation.GetGuiProjectSession => RenderRpcSerializer.Serialize(new GuiProjectSession { SessionId = id, SupportsBatch = true }),
                RenderOperation.InvokeGuiProject => RenderRpcSerializer.Serialize(await broker.InvokeAsync(id,
                    RenderRpcSerializer.Deserialize<GuiProjectRequest>(request.Payload), cancellationToken, request.ConnectionId,
                    editingSessionId, editingSessionRole).ConfigureAwait(false)),
                _ => throw new UnauthorizedAccessException("Operation is unavailable on a GUI project connection."),
            };
            return new() { RequestId = request.RequestId, Payload = payload };
        }

        private async ValueTask<RenderResponseEnvelope> DispatchHistoryAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
        {
            var restore = request.Operation == RenderOperation.RestoreProjectHistory
                ? RenderRpcSerializer.Deserialize<RestoreProjectHistoryRequest>(request.Payload) : null;
            var timeoutSeconds = restore?.TimeoutSeconds
                ?? RenderRpcSerializer.Deserialize<ProjectHistoryRequest>(request.Payload).TimeoutSeconds;
            if (timeoutSeconds is < 1 or > 3600) throw new ArgumentException("Invalid history request timeout.");

            if (request.Operation == RenderOperation.GetProjectHistory && broker._editing is { } editing)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    return new() { RequestId = request.RequestId, Payload = RenderRpcSerializer.Serialize(await editing.GetHistoryAsync(deadline.Token).ConfigureAwait(false)) };
                }
                catch (RenderRpcException ex) { return new() { RequestId = request.RequestId, Error = ex.Error }; }
            }

            var result = await broker.InvokeAsync(id, new GuiProjectRequest
            {
                Operation = request.Operation switch
                {
                    RenderOperation.GetProjectHistory => GuiProjectOperation.GetProjectHistory,
                    RenderOperation.UndoProjectHistory => GuiProjectOperation.UndoProjectHistory,
                    RenderOperation.RedoProjectHistory => GuiProjectOperation.RedoProjectHistory,
                    RenderOperation.RestoreProjectHistory => GuiProjectOperation.RestoreProjectHistory,
                    _ => throw new ArgumentOutOfRangeException(nameof(request.Operation)),
                },
                ParametersJson = restore is null ? "{}" : JsonSerializer.Serialize(new { restore.SnapshotId }),
                TimeoutSeconds = timeoutSeconds,
            }, cancellationToken, request.ConnectionId, editingSessionId, editingSessionRole).ConfigureAwait(false);
            if (result.Error is not null) return new() { RequestId = request.RequestId, Error = result.Error };

            var payload = request.Operation == RenderOperation.GetProjectHistory
                ? RenderRpcSerializer.Serialize(JsonSerializer.Deserialize<ProjectHistory>(result.Json)
                    ?? throw new InvalidOperationException("GUI returned an invalid project history."))
                : RenderRpcSerializer.Serialize(JsonSerializer.Deserialize<ProjectHistoryState>(result.Json)
                    ?? throw new InvalidOperationException("GUI returned an invalid project history state."));
            return new() { RequestId = request.RequestId, Payload = payload };
        }
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values) Close(session);
        _sessions.Clear();
    }
}
