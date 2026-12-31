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
    OpenEditingProjectResponse? OpenResult => null;
    Task EnsureRendererAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<(IRpcDispatcher Dispatcher, IAsyncDisposable? Connection)> ConnectEditingSessionAsync(
        CreateEditingSessionResponse session, string clientId, CancellationToken ct = default)
        => throw new NotSupportedException("Multi-client editing sessions are not supported by this worker host.");
    Task<OpenEditingProjectResponse> ConfirmRecoveryAsync(bool useSavedTimeline, Guid recoverySnapshotId, CancellationToken ct = default)
        => throw new NotSupportedException("Project recovery is not supported by this worker host.");
}

public sealed class ManagedProjectSessions : IRpcDispatcher, IAsyncDisposable
{
    private readonly ProjectManagementService _projects;
    private readonly Func<string, bool, CancellationToken, Task<IManagedProjectWorkers>> _start;
    private readonly Action<string> _writeStatus;
    private readonly int _timeoutSeconds;
    private readonly bool _exposeLocalAccess;
    private readonly bool _allowTakeover;
    private readonly RenderUploads? _renderUploads;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, ProjectHost> _hosts = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<Guid, ClientLease> _leases = [];
    private readonly HashSet<string> _openingRoots = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<Task> _closing = [];
    private readonly TaskCompletionSource _opensDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<Task> _dispose;
    private readonly Task _sweep;
    private int _opening;
    private bool _stopping;

    public ManagedProjectSessions(string root, int timeoutSeconds, Func<string, bool, CancellationToken, Task<IManagedProjectWorkers>> start,
        Action<string>? writeStatus = null, bool exposeLocalAccess = false, string? renderUploadsRoot = null, bool allowRemoteRender = false,
        bool? allowTakeover = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);
        _projects = new(root);
        _start = start;
        _writeStatus = writeStatus ?? Logger.Log;
        _timeoutSeconds = timeoutSeconds;
        _exposeLocalAccess = exposeLocalAccess;
        _allowTakeover = allowTakeover ?? exposeLocalAccess;
        if (allowRemoteRender && !string.IsNullOrWhiteSpace(renderUploadsRoot)) _renderUploads = new(renderUploadsRoot);
        _sweep = SweepAsync();
        _dispose = new(DisposeCoreAsync);
    }

    public int SessionCount
    {
        get { lock (_gate) return _leases.Count; }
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
                    args, request.OperationCode == (int)ProjectManagementOperation.OpenProjectSession,
                    string.IsNullOrWhiteSpace(args.ClientDisplayName) ? request.ClientId : args.ClientDisplayName,
                    cancellationToken).ConfigureAwait(false)),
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

    private async Task<ManagedProjectSessionInfo> OpenAsync(ProjectManagementRequest args, bool startRenderer, string clientDisplayName, CancellationToken ct)
    {
        string root = _exposeLocalAccess && string.IsNullOrEmpty(args.ProjectId)
            ? ProjectOpenLock.Canonicalize(args.LocalPath)
            : _projects.Resolve(args.ProjectId, local: false);
        return await OpenRootAsync(root, startRenderer, args.OpenMode, clientDisplayName, ct).ConfigureAwait(false);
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
            return await OpenRootAsync(root, startRenderer: true, ProjectOpenMode.Default, "remote-render", ct).ConfigureAwait(false);
        }
        catch
        {
            uploads.Discard(uploadId);
            throw;
        }
    }

    private async Task<ManagedProjectSessionInfo> OpenRootAsync(string root, bool startRenderer, ProjectOpenMode openMode,
        string clientDisplayName, CancellationToken ct)
    {
        if (!Enum.IsDefined(openMode))
            throw new ArgumentException($"Invalid project open mode '{openMode}'.");

        ProjectHost? existingHost;
        Task? takeoverClose = null;
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException();
            if (_openingRoots.Contains(root))
                throw new ProjectInUseException();

            if (_hosts.TryGetValue(root, out existingHost))
            {
                if (existingHost.Workers.Exited.IsCompleted)
                {
                    _ = RemoveHost(existingHost);
                    existingHost = null;
                }
                else if (openMode == ProjectOpenMode.TakeoverOwner)
                {
                    if (!_allowTakeover)
                        throw new UnauthorizedAccessException("Taking over an active project session is only supported in local Daemon mode.");
                    takeoverClose = RemoveHost(existingHost);
                    existingHost = null;
                }
                else if (openMode == ProjectOpenMode.Default)
                {
                    if (existingHost.OwnerLeaseId is { } oid && existingHost.Clients.TryGetValue(oid, out var ownerLease))
                    {
                        throw new RenderRpcException(new RemoteError
                        {
                            Code = RenderErrorCode.ProjectInUse,
                            Message = "This project is already open and its Owner role is currently occupied.",
                            Details = new ProjectOwnerOccupiedDetails(
                                OwnerOccupied: true,
                                CanJoin: true,
                                CanTakeover: _allowTakeover,
                                OwnerDisplayName: ownerLease.DisplayName,
                                ActiveSessionCount: existingHost.Clients.Count).Serialize(),
                        });
                    }
                }
            }
            else if (openMode is ProjectOpenMode.JoinAsMaster or ProjectOpenMode.JoinAsSlave)
            {
                throw new KeyNotFoundException("The project is no longer open in an active session.");
            }

            _openingRoots.Add(root);
            _opening++;
        }

        IManagedProjectWorkers? workers = null;
        IAsyncDisposable? childConnection = null;
        Guid? createdEditingSessionId = null;
        ProjectHost? createdChildOnHost = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));

            if (takeoverClose is not null)
            {
                _writeStatus($"Terminating active session for '{root}' to reclaim project ownership.");
                await takeoverClose.ConfigureAwait(false);
            }

            var effectiveName = string.IsNullOrWhiteSpace(clientDisplayName)
                ? $"client-{Guid.NewGuid():N}"[..16]
                : clientDisplayName.Trim();
            var transportKind = _exposeLocalAccess ? "Daemon" : "ProjectServer";

            if (existingHost is not null)
            {
                if (startRenderer && existingHost.Workers.Rendering is null)
                    await existingHost.Workers.EnsureRendererAsync(startup.Token).ConfigureAwait(false);

                if (openMode == ProjectOpenMode.Default)
                {
                    var leaseId = Guid.NewGuid();
                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    lock (_gate)
                    {
                        startup.Token.ThrowIfCancellationRequested();
                        if (_stopping || existingHost.Closed || existingHost.Workers.Exited.IsCompleted)
                            throw new KeyNotFoundException("The project session closed while reclaiming ownership.");
                        if (existingHost.OwnerLeaseId is { } oid && existingHost.Clients.TryGetValue(oid, out var currentOwner))
                        {
                            throw new RenderRpcException(new RemoteError
                            {
                                Code = RenderErrorCode.ProjectInUse,
                                Message = "This project is already open and its Owner role is currently occupied.",
                                Details = new ProjectOwnerOccupiedDetails(
                                    OwnerOccupied: true,
                                    CanJoin: true,
                                    CanTakeover: _allowTakeover,
                                    OwnerDisplayName: currentOwner.DisplayName,
                                    ActiveSessionCount: existingHost.Clients.Count).Serialize(),
                            });
                        }
                        var lease = new ClientLease(this, leaseId, existingHost, EditingSessionRole.Owner, existingHost.OwnerEditingSessionId,
                            Hash(token), effectiveName, transportKind, startRenderer, existingHost.Workers.Editing, null);
                        existingHost.OwnerLeaseId = lease.Id;
                        existingHost.Clients[lease.Id] = lease;
                        _leases[lease.Id] = lease;
                        _writeStatus($"Reclaimed Owner session {leaseId:D} for '{root}'.");
                        return WithRecoveryChoice(new()
                        {
                            SessionId = leaseId,
                            RelativeAddress = $"sessions/{leaseId:D}/",
                            Token = token,
                            TimeoutSeconds = _timeoutSeconds,
                            Role = EditingSessionRole.Owner,
                            EditingSessionId = existingHost.OwnerEditingSessionId,
                        }, existingHost.Workers);
                    }
                }
                else
                {
                    var role = openMode == ProjectOpenMode.JoinAsMaster ? EditingSessionRole.Master : EditingSessionRole.Slave;
                    createdChildOnHost = existingHost;
                    var createEnvelope = new RenderRequestEnvelope
                    {
                        RequestId = Guid.NewGuid(),
                        ProtocolVersion = RenderProtocol.CurrentVersion,
                        ClientId = "project-management",
                        OperationCode = (int)EditingOperation.CreateEditingSession,
                        Payload = RenderRpcSerializer.Serialize(new CreateEditingSessionRequest
                        {
                            Role = role,
                            DisplayName = effectiveName,
                            CreatePipe = true,
                            TransportKind = transportKind,
                        }),
                    };
                    var createResponse = await existingHost.Workers.Editing.DispatchAsync(createEnvelope, startup.Token).ConfigureAwait(false);
                    ProjectManagementClient.ThrowIfError(createResponse);
                    var created = RenderRpcSerializer.Deserialize<CreateEditingSessionResponse>(createResponse.Payload);
                    createdEditingSessionId = created.Session.SessionId;

                    var connected = await existingHost.Workers.ConnectEditingSessionAsync(created, effectiveName, startup.Token).ConfigureAwait(false);
                    childConnection = connected.Connection;

                    var leaseId = Guid.NewGuid();
                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    lock (_gate)
                    {
                        startup.Token.ThrowIfCancellationRequested();
                        if (_stopping || existingHost.Closed || existingHost.Workers.Exited.IsCompleted)
                            throw new KeyNotFoundException("The project session closed while joining.");
                        var lease = new ClientLease(this, leaseId, existingHost, role, created.Session.SessionId,
                            Hash(token), effectiveName, transportKind, startRenderer, connected.Dispatcher, childConnection);
                        existingHost.Clients[lease.Id] = lease;
                        _leases[lease.Id] = lease;
                        childConnection = null;
                        createdEditingSessionId = null;
                        createdChildOnHost = null;
                        _writeStatus($"Joined project session {leaseId:D} ({role}) for '{root}'.");
                        return WithRecoveryChoice(new()
                        {
                            SessionId = leaseId,
                            RelativeAddress = $"sessions/{leaseId:D}/",
                            Token = token,
                            TimeoutSeconds = _timeoutSeconds,
                            Role = role,
                            EditingSessionId = created.Session.SessionId,
                        }, existingHost.Workers);
                    }
                }
            }

            var id = Guid.NewGuid();
            _writeStatus($"Opening remote project session {id:D} for '{root}'.");
            workers = await _start(root, startRenderer, startup.Token).ConfigureAwait(false);
            var ownerEditingSessionId = await TryGetOwnerEditingSessionIdAsync(workers.Editing, startup.Token).ConfigureAwait(false);
            string ownerToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            ProjectHost host;
            lock (_gate)
            {
                startup.Token.ThrowIfCancellationRequested();
                if (_stopping || workers.Exited.IsCompleted)
                    throw new IOException("The project workers stopped during startup.");
                host = new(root, workers, ownerEditingSessionId);
                var lease = new ClientLease(this, id, host, EditingSessionRole.Owner, ownerEditingSessionId,
                    Hash(ownerToken), effectiveName, transportKind, startRenderer, workers.Editing, null);
                host.OwnerLeaseId = lease.Id;
                host.Clients[lease.Id] = lease;
                _hosts[root] = host;
                _leases[lease.Id] = lease;
                workers = null;
            }
            _ = WatchAsync(host);
            _writeStatus($"Remote project session {id:D} (Owner) is ready for '{root}'.");
            return WithRecoveryChoice(new()
            {
                SessionId = id,
                RelativeAddress = $"sessions/{id:D}/",
                Token = ownerToken,
                TimeoutSeconds = _timeoutSeconds,
                Role = EditingSessionRole.Owner,
                EditingSessionId = ownerEditingSessionId,
            }, host.Workers);
        }
        finally
        {
            if (childConnection is not null)
            {
                try { await childConnection.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Dispose joined editing connection after failure"); }
            }
            if (createdEditingSessionId is { } revokeId && createdChildOnHost is { } hostToRevoke)
            {
                _ = BestEffortRevokeEditingSessionAsync(hostToRevoke.Workers.Editing, revokeId);
            }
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

    private static ManagedProjectSessionInfo WithRecoveryChoice(ManagedProjectSessionInfo info, IManagedProjectWorkers workers)
    {
        if (workers.OpenResult is not { NeedsRecoveryChoice: true } open) return info;
        info.NeedsRecoveryChoice = true;
        info.SavedTimeline = open.SavedTimeline;
        info.LatestSnapshot = open.LatestSnapshot;
        return info;
    }

    private static async Task<Guid> TryGetOwnerEditingSessionIdAsync(IRpcDispatcher editing, CancellationToken ct)
    {
        try
        {
            var response = await editing.DispatchAsync(new RenderRequestEnvelope
            {
                RequestId = Guid.NewGuid(),
                ProtocolVersion = RenderProtocol.CurrentVersion,
                ClientId = "project-management",
                OperationCode = (int)EditingOperation.GetSessionInfo,
                Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
            }, ct).ConfigureAwait(false);
            if (response.Error is null && response.Payload.Length > 0)
                return RenderRpcSerializer.Deserialize<EditingSessionInfo>(response.Payload).SessionId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Log(ex, "Query owner editing session info");
        }
        return Guid.Empty;
    }

    public SessionUse? Acquire(Guid id, string token, out RenderErrorCode code)
    {
        lock (_gate)
        {
            code = Authenticate(id, token, out var lease);
            if (lease is null) return null;
            lease.InUse++;
            lease.LastActivityUtc = DateTime.UtcNow;
            return new(this, lease);
        }
    }

    public async ValueTask<RenderResponseEnvelope> DispatchSessionAsync(Guid id, string token, RenderRequestEnvelope request)
    {
        Task? closing = null;
        ClientLease? recoveryLease = null;
        ProjectManagementRequest? recoveryRequest = null;
        lock (_gate)
        {
            var code = Authenticate(id, token, out var lease);
            if (lease is null) return RouteError(request, code);
            switch ((ProjectManagementOperation)request.OperationCode)
            {
                case ProjectManagementOperation.RenewProjectSession:
                    lease.LastUsed = Stopwatch.GetTimestamp();
                    lease.LastActivityUtc = DateTime.UtcNow;
                    break;
                case ProjectManagementOperation.CloseProjectSession:
                    closing = RemoveLease(lease, revokeInEditingServer: true);
                    break;
                case ProjectManagementOperation.ConfirmProjectRecovery:
                    if (!lease.Role.IsMasterOrOwner())
                        return Error(request, RenderErrorCode.Unauthorized, "Only an Owner or Master session can confirm project recovery.");
                    recoveryLease = lease;
                    recoveryRequest = RenderRpcSerializer.Deserialize<ProjectManagementRequest>(request.Payload);
                    break;
                default:
                    return Error(request, RenderErrorCode.Unsupported, "Unsupported session operation.");
            }
        }
        if (closing is not null) await closing.ConfigureAwait(false);
        if (recoveryLease is not null && recoveryRequest is not null)
        {
            try
            {
                return Reply(request, await recoveryLease.Host.Workers.ConfirmRecoveryAsync(
                    recoveryRequest.UseSavedTimeline, recoveryRequest.RecoverySnapshotId).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Confirm project recovery choice");
                return Failure(request, ex);
            }
        }
        return Reply(request, new EmptyResponse());
    }

    public static RenderResponseEnvelope RouteError(RenderRequestEnvelope request, RenderErrorCode code) =>
        Error(request, code, code == RenderErrorCode.Unauthorized ? "A valid session token is required." : "The project session is closed.");

    private RenderErrorCode Authenticate(Guid id, string token, out ClientLease? lease)
    {
        if (!_leases.TryGetValue(id, out lease)) return RenderErrorCode.SessionNotFound;
        if (lease.Revoked || lease.Host.Closed || lease.Host.Workers.Exited.IsCompleted ||
            lease.InUse == 0 && Stopwatch.GetElapsedTime(lease.LastUsed).TotalSeconds >= _timeoutSeconds)
        {
            if (!lease.Revoked) _ = RemoveLease(lease, revokeInEditingServer: true);
            lease = null;
            return RenderErrorCode.SessionNotFound;
        }
        if (CryptographicOperations.FixedTimeEquals(lease.TokenHash, Hash(token))) return RenderErrorCode.None;
        lease = null;
        return RenderErrorCode.Unauthorized;
    }

    private async Task SweepAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                lock (_gate)
                    foreach (var lease in _leases.Values.Where(l =>
                                 l.InUse == 0 && Stopwatch.GetElapsedTime(l.LastUsed).TotalSeconds >= _timeoutSeconds).ToArray())
                        RemoveLease(lease, revokeInEditingServer: true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task WatchAsync(ProjectHost host)
    {
        try { await host.Workers.Exited.ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log(ex, "Watch project workers"); }
        lock (_gate)
            if (_hosts.TryGetValue(host.Root, out var active) && ReferenceEquals(active, host))
                RemoveHost(host);
    }

    private Task RemoveHost(ProjectHost host, ClientLease? closingLease = null)
    {
        if (host.Closed) return host.CloseTask ?? Task.CompletedTask;
        host.Closed = true;
        _hosts.Remove(host.Root);
        var clients = closingLease is null
            ? host.Clients.Values.ToArray()
            : [.. host.Clients.Values, closingLease];
        host.Clients.Clear();
        host.OwnerLeaseId = null;
        foreach (var client in clients)
        {
            client.Revoked = true;
            _leases.Remove(client.Id);
            if (client.InUse == 0) client.Drained.TrySetResult();
        }
        var close = Task.Run(async () =>
        {
            try
            {
                try { await host.HostLifetime.CancelAsync().ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Cancel project host requests"); }
                foreach (var client in clients)
                {
                    try { await client.Lifetime.CancelAsync().ConfigureAwait(false); }
                    catch (Exception ex) { Logger.Log(ex, "Cancel client lease requests"); }
                }
                await Task.WhenAll(clients.Select(c => c.Drained.Task)).ConfigureAwait(false);
                foreach (var client in clients)
                {
                    if (client.OwnedEditingConnection is { } conn)
                    {
                        try { await conn.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex) { Logger.Log(ex, "Dispose client editing connection"); }
                    }
                    client.Lifetime.Dispose();
                }
                await host.Workers.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.Log(ex, "Close project host"); }
            finally { host.HostLifetime.Dispose(); }
        });
        host.CloseTask = close;
        TrackCloseTask(close);
        return close;
    }

    private Task RemoveLease(ClientLease lease, bool revokeInEditingServer)
    {
        if (lease.Revoked) return Task.CompletedTask;
        lease.Revoked = true;
        _leases.Remove(lease.Id);
        var host = lease.Host;
        host.Clients.Remove(lease.Id);
        if (host.OwnerLeaseId == lease.Id) host.OwnerLeaseId = null;
        if (lease.InUse == 0) lease.Drained.TrySetResult();

        if (host.Clients.Count == 0 && !host.Closed)
            return RemoveHost(host, closingLease: lease);

        var close = Task.Run(async () =>
        {
            try
            {
                try { await lease.Lifetime.CancelAsync().ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Cancel client lease requests"); }
                await lease.Drained.Task.ConfigureAwait(false);
                if (lease.OwnedEditingConnection is { } conn)
                {
                    try { await conn.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { Logger.Log(ex, "Dispose client editing connection"); }
                }
                if (!host.Closed && !host.Workers.Exited.IsCompleted)
                {
                    if (lease.Role != EditingSessionRole.Owner && revokeInEditingServer && lease.EditingSessionId != Guid.Empty)
                        await BestEffortRevokeEditingSessionAsync(host.Workers.Editing, lease.EditingSessionId).ConfigureAwait(false);
                    else if (lease.Role == EditingSessionRole.Owner)
                        await BestEffortReleaseOwnerLocksAsync(host.Workers.Editing).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Logger.Log(ex, "Close client lease"); }
            finally { lease.Lifetime.Dispose(); }
        });
        TrackCloseTask(close);
        return close;
    }

    private void TerminateLeaseByEditingSessionId(ProjectHost host, Guid editingSessionId)
    {
        if (editingSessionId == Guid.Empty) return;
        lock (_gate)
        {
            var target = host.Clients.Values.FirstOrDefault(c => c.EditingSessionId == editingSessionId && c.Role != EditingSessionRole.Owner);
            if (target is not null)
                RemoveLease(target, revokeInEditingServer: false);
        }
    }

    private void EnrichSessionList(ProjectHost host, EditingSessionListResponse list)
    {
        lock (_gate)
        {
            foreach (var info in list.Sessions)
            {
                ClientLease? match = null;
                if (info.Role == EditingSessionRole.Owner && host.OwnerLeaseId is { } oid)
                    host.Clients.TryGetValue(oid, out match);
                else
                    match = host.Clients.Values.FirstOrDefault(c => c.EditingSessionId == info.SessionId);

                if (match is not null)
                {
                    info.DisplayName = match.DisplayName;
                    info.TransportKind = match.TransportKind;
                    info.Connected = true;
                    info.ActiveConnectionCount = Math.Max(1, info.ActiveConnectionCount);
                    info.LastActivityUtc = match.LastActivityUtc;
                }
                else if (info.Role == EditingSessionRole.Owner)
                {
                    info.Connected = false;
                    info.ActiveConnectionCount = 0;
                }
            }
        }
    }

    private void TrackCloseTask(Task close)
    {
        _closing.Add(close);
        _ = ForgetAsync();

        async Task ForgetAsync()
        {
            await close.ConfigureAwait(false);
            lock (_gate) _closing.Remove(close);
        }
    }

    private static async Task BestEffortRevokeEditingSessionAsync(IRpcDispatcher ownerEditing, Guid editingSessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ownerEditing.DispatchAsync(new RenderRequestEnvelope
            {
                RequestId = Guid.NewGuid(),
                ProtocolVersion = RenderProtocol.CurrentVersion,
                ClientId = "project-management",
                OperationCode = (int)EditingOperation.RevokeEditingSession,
                Payload = RenderRpcSerializer.Serialize(new RevokeEditingSessionRequest
                {
                    SessionId = editingSessionId,
                    CommitDirty = false,
                }),
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.Log(ex, $"Revoke editing session {editingSessionId:D} during lease close"); }
    }

    private static async Task BestEffortReleaseOwnerLocksAsync(IRpcDispatcher ownerEditing)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ownerEditing.DispatchAsync(new RenderRequestEnvelope
            {
                RequestId = Guid.NewGuid(),
                ProtocolVersion = RenderProtocol.CurrentVersion,
                ClientId = "project-management",
                OperationCode = (int)EditingOperation.ReleaseClipLocks,
                Payload = RenderRpcSerializer.Serialize(new ReleaseClipLocksRequest
                {
                    Force = false,
                    Rollback = true,
                }),
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.Log(ex, "Release owner clip locks during lease close"); }
    }

    private void Release(ClientLease lease)
    {
        lock (_gate)
        {
            --lease.InUse;
            lease.LastUsed = Stopwatch.GetTimestamp();
            if (lease.InUse == 0 && lease.Revoked) lease.Drained.TrySetResult();
        }
    }

    private async Task DisposeCoreAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_opening == 0) _opensDrained.TrySetResult();
            foreach (var host in _hosts.Values.ToArray()) RemoveHost(host);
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

    internal sealed class ProjectHost(string root, IManagedProjectWorkers workers, Guid ownerEditingSessionId)
    {
        internal string Root { get; } = root;
        internal IManagedProjectWorkers Workers { get; } = workers;
        internal Guid OwnerEditingSessionId { get; } = ownerEditingSessionId;
        internal Guid? OwnerLeaseId { get; set; }
        internal Dictionary<Guid, ClientLease> Clients { get; } = [];
        internal CancellationTokenSource HostLifetime { get; } = new();
        internal bool Closed { get; set; }
        internal Task? CloseTask { get; set; }
    }

    internal sealed class ClientLease
    {
        internal ClientLease(ManagedProjectSessions owner, Guid id, ProjectHost host, EditingSessionRole role,
            Guid editingSessionId, byte[] tokenHash, string displayName, string transportKind,
            bool requestedServerRenderer, IRpcDispatcher innerEditing, IAsyncDisposable? ownedEditingConnection)
        {
            Id = id;
            Host = host;
            Role = role;
            EditingSessionId = editingSessionId;
            TokenHash = tokenHash;
            DisplayName = displayName;
            TransportKind = transportKind;
            RequestedServerRenderer = requestedServerRenderer;
            OwnedEditingConnection = ownedEditingConnection;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(host.HostLifetime.Token);
            EditingDispatcher = new ManagedLeaseEditingDispatcher(owner, this, innerEditing);
        }

        internal Guid Id { get; }
        internal ProjectHost Host { get; }
        internal EditingSessionRole Role { get; }
        internal Guid EditingSessionId { get; }
        internal byte[] TokenHash { get; }
        internal string DisplayName { get; }
        internal string TransportKind { get; }
        internal bool RequestedServerRenderer { get; }
        internal IRpcDispatcher EditingDispatcher { get; }
        internal IAsyncDisposable? OwnedEditingConnection { get; }
        internal CancellationTokenSource Lifetime { get; }
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Revoked { get; set; }
        internal int InUse;
        internal long LastUsed = Stopwatch.GetTimestamp();
        internal DateTime LastActivityUtc = DateTime.UtcNow;
    }

    private sealed class ManagedLeaseEditingDispatcher(ManagedProjectSessions owner, ClientLease lease, IRpcDispatcher inner) : IRpcDispatcher
    {
        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            if (lease.Revoked || lease.Host.Closed)
                return RouteError(request, RenderErrorCode.SessionNotFound);

            lease.LastActivityUtc = DateTime.UtcNow;
            var op = (EditingOperation)request.OperationCode;
            RevokeEditingSessionRequest? revokeRequest = null;
            if (op == EditingOperation.RevokeEditingSession)
            {
                try { revokeRequest = RenderRpcSerializer.Deserialize<RevokeEditingSessionRequest>(request.Payload); }
                catch { }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lifetime.Token);
            var response = await inner.DispatchAsync(request, linked.Token).ConfigureAwait(false);
            if (response.Error is not null) return response;

            if (op == EditingOperation.GetSessionInfo && response.Payload.Length > 0)
            {
                var info = RenderRpcSerializer.Deserialize<EditingSessionInfo>(response.Payload);
                info.DisplayName = lease.DisplayName;
                info.TransportKind = lease.TransportKind;
                info.Connected = true;
                info.ActiveConnectionCount = Math.Max(1, info.ActiveConnectionCount);
                info.LastActivityUtc = lease.LastActivityUtc;
                response.Payload = RenderRpcSerializer.Serialize(info);
            }
            else if (op == EditingOperation.ListEditingSessions && response.Payload.Length > 0)
            {
                var list = RenderRpcSerializer.Deserialize<EditingSessionListResponse>(response.Payload);
                owner.EnrichSessionList(lease.Host, list);
                response.Payload = RenderRpcSerializer.Serialize(list);
            }
            else if (op == EditingOperation.RevokeEditingSession && revokeRequest is not null)
            {
                owner.TerminateLeaseByEditingSessionId(lease.Host, revokeRequest.SessionId);
            }

            return response;
        }
    }

    public sealed class SessionUse : IDisposable
    {
        private ManagedProjectSessions? _owner;
        private readonly ClientLease _lease;
        internal SessionUse(ManagedProjectSessions owner, ClientLease lease) { _owner = owner; _lease = lease; }
        public IManagedProjectWorkers Workers => _lease.Host.Workers;
        public IRpcDispatcher Editing => _lease.EditingDispatcher;
        public IRpcDispatcher? Rendering => _lease.Host.Workers.Rendering;
        public bool AllowsClientMedia => !_lease.RequestedServerRenderer || _lease.Host.Workers.Rendering is null;
        public CancellationToken CancellationToken => _lease.Lifetime.Token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_lease);
    }
}
