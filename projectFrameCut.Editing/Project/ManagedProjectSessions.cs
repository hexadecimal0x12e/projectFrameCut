using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectManagementService;

namespace projectFrameCut.Editing;

public interface IManagedProjectWorkers : IAsyncDisposable
{
    IRpcDispatcher Editing { get; }
    IRpcDispatcher? Rendering { get; }
    Task Exited { get; }
}

public sealed class ManagedProjectSessions : IRpcDispatcher, IAsyncDisposable
{
    private readonly ProjectManagementService _projects;
    private readonly Func<string, bool, CancellationToken, Task<IManagedProjectWorkers>> _start;
    private readonly Action<string> _writeStatus;
    private readonly int _timeoutSeconds;
    private readonly bool _exposeLocalAccess;
    private readonly RenderUploads? _renderUploads;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly HashSet<string> _openingRoots = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<Task> _closing = [];
    private readonly TaskCompletionSource _opensDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<Task> _dispose;
    private readonly Task _sweep;
    private int _opening;
    private bool _stopping;

    public ManagedProjectSessions(string root, int timeoutSeconds, Func<string, bool, CancellationToken, Task<IManagedProjectWorkers>> start,
        Action<string>? writeStatus = null, bool exposeLocalAccess = false, string? renderUploadsRoot = null, bool allowRemoteRender = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);
        _projects = new(root);
        _start = start;
        _writeStatus = writeStatus ?? Logger.Log;
        _timeoutSeconds = timeoutSeconds;
        _exposeLocalAccess = exposeLocalAccess;
        if (allowRemoteRender && !string.IsNullOrWhiteSpace(renderUploadsRoot)) _renderUploads = new(renderUploadsRoot);
        _sweep = SweepAsync();
        _dispose = new(DisposeCoreAsync);
    }

    public int SessionCount
    {
        get { lock (_gate) return _sessions.Count; }
    }

    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        try
        {
            var operation = (ProjectManagementOperation)request.OperationCode;
            var args = operation == ProjectManagementOperation.ListProjects
                ? new ProjectManagementRequest()
                : RenderRpcSerializer.Deserialize<ProjectManagementRequest>(request.Payload);
            if (operation is ProjectManagementOperation.BeginRenderUpload or ProjectManagementOperation.AppendRenderUpload
                    or ProjectManagementOperation.CancelRenderUpload or ProjectManagementOperation.OpenRenderSession
                && _renderUploads is null)
                return Error(request, RenderErrorCode.Unsupported, "This server has not enabled remote rendering.");
            return operation switch
            {
                ProjectManagementOperation.ListProjects => Reply(request, _projects.List(_exposeLocalAccess)),
                ProjectManagementOperation.ReadProjectThumbnail => Reply(request, _projects.ReadThumbnail(args.ProjectId)),
                ProjectManagementOperation.CreateProject => Reply(request, _projects.CreateRemote(args, cancellationToken)),
                ProjectManagementOperation.RenameProject => Reply(request, _projects.RenameRemote(args.ProjectId, args.Name)),
                ProjectManagementOperation.DeleteProject => Reply(request, _projects.DeleteRemote(args.ProjectId)),
                ProjectManagementOperation.OpenProjectSession or ProjectManagementOperation.OpenEditingSession => Reply(request, await OpenAsync(
                    args, request.OperationCode == (int)ProjectManagementOperation.OpenProjectSession, cancellationToken).ConfigureAwait(false)),
                ProjectManagementOperation.BeginRenderUpload => Reply(request,
                    _renderUploads!.Begin(args.Name, args.Length)),
                ProjectManagementOperation.AppendRenderUpload => await AppendRenderUploadAsync(request, args, cancellationToken).ConfigureAwait(false),
                ProjectManagementOperation.CancelRenderUpload => Reply(request, CancelRenderUpload(args.UploadId)),
                ProjectManagementOperation.OpenRenderSession => Reply(request,
                    await OpenRenderSessionAsync(args.UploadId, cancellationToken).ConfigureAwait(false)),
                _ => Error(request, RenderErrorCode.Unsupported, "Unsupported project management operation.")
            };
        }
        catch (Exception ex) { return Failure(request, ex); }
    }

    private async Task<ManagedProjectSessionInfo> OpenAsync(ProjectManagementRequest args, bool startRenderer, CancellationToken ct)
    {
        string root = _exposeLocalAccess && string.IsNullOrEmpty(args.ProjectId)
            ? ProjectOpenLock.Canonicalize(args.LocalPath)
            : _projects.Resolve(args.ProjectId, local: false);
        return await OpenRootAsync(root, startRenderer, ct).ConfigureAwait(false);
    }

    private async Task<RenderResponseEnvelope> AppendRenderUploadAsync(RenderRequestEnvelope request, ProjectManagementRequest args, CancellationToken ct)
    {
        await _renderUploads!.AppendAsync(args.UploadId, args.Offset, args.Content, ct).ConfigureAwait(false);
        return Reply(request, new EmptyResponse());
    }

    private EmptyResponse CancelRenderUpload(Guid uploadId)
    {
        _renderUploads!.Cancel(uploadId);
        return new();
    }

    private async Task<ManagedProjectSessionInfo> OpenRenderSessionAsync(Guid uploadId, CancellationToken ct)
    {
        var uploads = _renderUploads ?? throw new InvalidOperationException("Remote rendering is disabled.");
        string root = uploads.Extract(uploadId);
        try
        {
            return await OpenRootAsync(root, startRenderer: true, ct).ConfigureAwait(false);
        }
        catch
        {
            uploads.Discard(uploadId);
            throw;
        }
    }

    private async Task<ManagedProjectSessionInfo> OpenRootAsync(string root, bool startRenderer, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException();
            if (_openingRoots.Contains(root) ||
                _sessions.Values.Any(session => string.Equals(session.Root, root, ProjectOpenLock.PathComparison)))
                throw new ProjectInUseException();
            _openingRoots.Add(root);
            _opening++;
        }
        var id = Guid.NewGuid();
        IManagedProjectWorkers? workers = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            _writeStatus($"Opening remote project session {id:D} for '{root}'.");
            workers = await _start(root, startRenderer, startup.Token).ConfigureAwait(false);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Session session;
            lock (_gate)
            {
                startup.Token.ThrowIfCancellationRequested();
                if (_stopping || workers.Exited.IsCompleted)
                    throw new IOException("The project workers stopped during startup.");
                session = new(id, root, Hash(token), workers);
                _sessions.Add(id, session);
                workers = null;
            }
            _ = WatchAsync(session);
            _writeStatus($"Remote project session {id:D} is ready for '{root}'.");
            return new() { SessionId = id, RelativeAddress = $"sessions/{id:D}/", Token = token, TimeoutSeconds = _timeoutSeconds };
        }
        finally
        {
            try { if (workers is not null) await workers.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                lock (_gate)
                {
                    _openingRoots.Remove(root);
                    if (--_opening == 0 && _stopping) _opensDrained.TrySetResult();
                }
            }
        }
    }

    public SessionUse? Acquire(Guid id, string token, out RenderErrorCode code)
    {
        lock (_gate)
        {
            code = Authenticate(id, token, out var session);
            if (session is null) return null;
            session.InUse++;
            return new(this, session);
        }
    }

    public async ValueTask<RenderResponseEnvelope> DispatchSessionAsync(Guid id, string token, RenderRequestEnvelope request)
    {
        Task? closing = null;
        lock (_gate)
        {
            var code = Authenticate(id, token, out var session);
            if (session is null) return RouteError(request, code);
            switch ((ProjectManagementOperation)request.OperationCode)
            {
                case ProjectManagementOperation.RenewProjectSession:
                    session.LastUsed = Stopwatch.GetTimestamp();
                    break;
                case ProjectManagementOperation.CloseProjectSession:
                    closing = Remove(session);
                    break;
                default:
                    return Error(request, RenderErrorCode.Unsupported, "Unsupported session operation.");
            }
        }
        if (closing is not null) await closing.ConfigureAwait(false);
        return Reply(request, new EmptyResponse());
    }

    public static RenderResponseEnvelope RouteError(RenderRequestEnvelope request, RenderErrorCode code) =>
        Error(request, code, code == RenderErrorCode.Unauthorized ? "A valid session token is required." : "The project session is closed.");

    private RenderErrorCode Authenticate(Guid id, string token, out Session? session)
    {
        if (!_sessions.TryGetValue(id, out session)) return RenderErrorCode.SessionNotFound;
        if (session.Workers.Exited.IsCompleted ||
            session.InUse == 0 && Stopwatch.GetElapsedTime(session.LastUsed).TotalSeconds >= _timeoutSeconds)
        {
            Remove(session);
            session = null;
            return RenderErrorCode.SessionNotFound;
        }
        if (CryptographicOperations.FixedTimeEquals(session.TokenHash, Hash(token))) return RenderErrorCode.None;
        session = null;
        return RenderErrorCode.Unauthorized;
    }

    private async Task SweepAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                lock (_gate)
                    foreach (var session in _sessions.Values.Where(s =>
                                 s.InUse == 0 && Stopwatch.GetElapsedTime(s.LastUsed).TotalSeconds >= _timeoutSeconds).ToArray())
                        Remove(session);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task WatchAsync(Session session)
    {
        try { await session.Workers.Exited.ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log(ex, "Watch project workers"); }
        lock (_gate)
            if (_sessions.ContainsKey(session.Id)) Remove(session);
    }

    private Task Remove(Session session)
    {
        _sessions.Remove(session.Id);
        if (session.InUse == 0) session.Drained.TrySetResult();
        var close = Task.Run(async () =>
        {
            try
            {
                try { await session.Lifetime.CancelAsync().ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Cancel project session requests"); }
                await session.Drained.Task.ConfigureAwait(false);
                await session.Workers.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.Log(ex, "Close project session"); }
            finally { session.Lifetime.Dispose(); }
        });
        _closing.Add(close);
        _ = ForgetAsync();
        return close;

        async Task ForgetAsync()
        {
            await close.ConfigureAwait(false);
            lock (_gate) _closing.Remove(close);
        }
    }

    private void Release(Session session)
    {
        lock (_gate)
        {
            --session.InUse;
            session.LastUsed = Stopwatch.GetTimestamp();
            if (session.InUse == 0 && !_sessions.ContainsKey(session.Id)) session.Drained.TrySetResult();
        }
    }

    private async Task DisposeCoreAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_opening == 0) _opensDrained.TrySetResult();
            foreach (var session in _sessions.Values.ToArray()) Remove(session);
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _opensDrained.Task.ConfigureAwait(false);
        Task[] closing;
        lock (_gate) closing = [.. _closing];
        await Task.WhenAll(closing).ConfigureAwait(false);
        await _sweep.ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    public ValueTask DisposeAsync() => new(_dispose.Value);

    internal sealed class Session(Guid id, string root, byte[] tokenHash, IManagedProjectWorkers workers)
    {
        internal Guid Id { get; } = id;
        internal string Root { get; } = root;
        internal byte[] TokenHash { get; } = tokenHash;
        internal IManagedProjectWorkers Workers { get; } = workers;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int InUse;
        internal long LastUsed = Stopwatch.GetTimestamp();
    }

    public sealed class SessionUse : IDisposable
    {
        private ManagedProjectSessions? _owner;
        private readonly Session _session;
        internal SessionUse(ManagedProjectSessions owner, Session session) { _owner = owner; _session = session; }
        public IManagedProjectWorkers Workers => _session.Workers;
        public CancellationToken CancellationToken => _session.Lifetime.Token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_session);
    }
}
