using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectManagementService;

namespace projectFrameCut.Services;

internal static class LocalDaemonHost
{
    public static async Task<int> RunAsync(string userDataRoot, string projectsRoot, string appDataRoot, int timeoutSeconds, string? allowed,
        string? ffmpegRoot, int? hostProcessId, CancellationToken ct)
    {
        var basicRoot = MauiProgram.BasicDataPath;
#if DEBUG
        if (File.Exists(Path.Combine(DaemonDescriptor.GetDirectory(basicRoot), "stuck.flag")))
        {
            Logger.Log("Found stuck.flag; blocking local daemon startup for testing.");
            Thread.Sleep(Timeout.Infinite);
        }
#endif
        var directory = DaemonDescriptor.GetDirectory(basicRoot);
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var lockPath = Path.Combine(directory, "daemon.lock");
        FileStream lockFile;
        try { lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Logger.Log("Another local daemon instance is already running.");
            return 0;
        }

        await using (lockFile)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
#if !ANDROID && !iDevices
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                lifetime.Cancel();
            };
#endif
            var descriptor = new DaemonDescriptor
            {
                ProtocolVersion = DaemonDescriptor.CurrentProtocolVersion,
                ServerId = Guid.NewGuid(),
                DisplayName = $"{MauiProgram.AssemblyName} local daemon - {Environment.MachineName}@{Environment.UserName}",
                PipeName = OperatingSystem.IsWindows() ? $"pjfc-daemon-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(basicRoot)))[..32].ToLowerInvariant()}" : string.Empty,
                SocketPath = OperatingSystem.IsWindows() ? string.Empty : Path.Combine(directory, "daemon.sock"),
                Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ProcessId = Environment.ProcessId,
                StartedAtUtc = DateTime.UtcNow,
            };
            await DaemonDescriptor.WriteAsync(basicRoot, descriptor, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await using var sessions = new ManagedProjectSessions(projectsRoot, timeoutSeconds,
                    (root, startRenderer, token) => projectFrameCutServer.StartAsync(root, startRenderer,
                        userDataRoot, appDataRoot, allowed, ffmpegRoot, token, allowLocalFiles: true),
                    message => Logger.Log(message), exposeLocalAccess: true);
                await using var dispatcher = new DaemonDispatcher(sessions, descriptor, lifetime.Cancel, projectsRoot, lifetime.Token);
                if (hostProcessId is > 0) await dispatcher.SetHostProcessAsync(hostProcessId.Value, null, "", "").ConfigureAwait(false);
                Logger.Log($"Local daemon {descriptor.ServerId:D} started.");
                try
                {
                    if (OperatingSystem.IsWindows())
                        await new NamedPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message))
                            .ListenConcurrentAsync(descriptor.PipeName, descriptor.Token, cancellationToken: lifetime.Token)
                            .ConfigureAwait(false);
                    else
                        await new UnixSocketRenderServer(dispatcher).RunConcurrentAsync(descriptor.SocketPath,
                            descriptor.Token, lifetime.Token).ConfigureAwait(false);
                    return 0;
                }
                finally
                {
                    lifetime.Cancel();
                }
            }
            finally
            {
                DaemonDescriptor.Delete(basicRoot);
                Logger.Log("Local daemon stopped.");
            }
        }
    }

    public static async Task<int> ShutdownAsync(CancellationToken ct)
    {
        var descriptor = await DaemonDescriptor.ReadAsync(MauiProgram.BasicDataPath, ct).ConfigureAwait(false);
        if (descriptor is null)
        {
            Console.Error.WriteLine("No local daemon is running.");
            return 0;
        }
        await using IRenderTransport transport = descriptor.IsUnixSocket
            ? new UnixSocketRenderClientTransport(descriptor.SocketPath, descriptor.Token, $"daemon-shutdown-{Guid.NewGuid():N}")
            : new NamedPipeRenderClientTransport(descriptor.PipeName, descriptor.Token, $"daemon-shutdown-{Guid.NewGuid():N}");
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await transport.SendAsync(new RenderRequestEnvelope
                {
                    OperationCode = (int)DaemonOperation.Shutdown,
                    Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RenderPipeException or OperationCanceledException)
            {
                Logger.Log(ex, "Request local daemon shutdown");
            }
        }
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(descriptor.ProcessId);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (ArgumentException) { }
        return 0;
    }

    private static async Task WatchHostProcessAsync(int hostProcessId, DaemonDispatcher dispatcher, CancellationToken ct)
    {
        try
        {
            using var host = System.Diagnostics.Process.GetProcessById(hostProcessId);
            await host.WaitForExitAsync(ct).ConfigureAwait(false);
            var exitCode = host.ExitCode;
            var restartTarget = dispatcher.RestartTarget;
            await dispatcher.CloseHostSessionsAsync().ConfigureAwait(false);
            if (exitCode == 0 || exitCode == -1)
            {
                Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}; skipping crash restart.");
                return;
            }

            var projectIdentifier = restartTarget.Identifier;
            if (string.IsNullOrWhiteSpace(projectIdentifier))
            {
                Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}, but no restart project identifier was recorded.", "warning");
                return;
            }

            Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}; restarting project {projectIdentifier}.");
            RestartClient(projectIdentifier, restartTarget.AppUserModelId, restartTarget.ExecutablePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Monitor GUI host process {hostProcessId} for crash restart");
        }
    }

    private static void RestartClient(string projectIdentifier, string appUserModelId, string executablePath)
    {
#if WINDOWS
        if (!string.IsNullOrWhiteSpace(appUserModelId))
        {
            int result = LocalDaemon.ActivateApplication(appUserModelId, projectIdentifier);
            if (result < 0) System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(result);
            return;
        }
#endif
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            throw new InvalidOperationException("Cannot locate the GUI executable for the monitored process.");
        var info = new System.Diagnostics.ProcessStartInfo(executablePath) { UseShellExecute = false };
        info.ArgumentList.Add(projectIdentifier);
        using var process = System.Diagnostics.Process.Start(info)
            ?? throw new InvalidOperationException("Cannot start the projectFrameCut GUI.");
        Logger.Log($"Started projectFrameCut process {process.Id} for project {projectIdentifier}.");
    }

    private sealed class DaemonDispatcher(ManagedProjectSessions sessions, DaemonDescriptor descriptor, Action shutdown, string projectsRoot,
        CancellationToken lifetimeToken) : IRpcDispatcher, IAsyncDisposable
    {
        private readonly ProjectManagementService _projectManagement = new(projectsRoot);
        private readonly object _projectGate = new();
        private readonly SemaphoreSlim _hostMonitorGate = new(1, 1);
        private readonly SemaphoreSlim _hostSessionGate = new(1, 1);
        private readonly Dictionary<Guid, (string? ProjectId, string Token)> _hostSessions = [];
        private CancellationTokenSource? _hostMonitorCancellation;
        private Task _hostMonitorTask = Task.CompletedTask;
        private int _hostProcessId;
        private bool _hostSessionsClosing;
        private string? _restartProjectIdentifier;
        private string _appUserModelId = "";
        private string _executablePath = "";

        public (string? Identifier, string AppUserModelId, string ExecutablePath) RestartTarget
        {
            get { lock (_projectGate) return (_restartProjectIdentifier, _appUserModelId, _executablePath); }
        }

        public async Task CloseHostSessionsAsync()
        {
            await _hostSessionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                KeyValuePair<Guid, (string? ProjectId, string Token)>[] hostSessions;
                lock (_projectGate)
                {
                    _hostSessionsClosing = true;
                    hostSessions = [.. _hostSessions];
                    _hostSessions.Clear();
                    _restartProjectIdentifier = null;
                }

                foreach (var (sessionId, session) in hostSessions)
                    await CloseHostSessionAsync(sessionId, session.Token).ConfigureAwait(false);
            }
            finally { _hostSessionGate.Release(); }
        }

        private async Task CloseHostSessionAsync(Guid sessionId, string token)
        {
            try
            {
                var request = ProjectManagementClient.CreateRequest(ProjectManagementOperation.CloseProjectSession, new ProjectManagementRequest());
                var response = await sessions.DispatchSessionAsync(sessionId, token, request).ConfigureAwait(false);
                if (response.Error is { } error)
                    Logger.Log($"Close daemon project session {sessionId:D} after GUI exit failed: {error.Message}", "warning");
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Close daemon project session {sessionId:D} after GUI exit");
            }
        }

        public async Task SetHostProcessAsync(int processId, string? projectIdentifier, string appUserModelId, string executablePath,
            bool clearProjectIdentifier = false)
        {
            if (processId < 0) throw new ArgumentOutOfRangeException(nameof(processId));
            await _hostMonitorGate.WaitAsync(lifetimeToken).ConfigureAwait(false);
            try
            {
                var newHostProcess = _hostProcessId != processId;
                _hostMonitorCancellation?.Cancel();
                await _hostMonitorTask.ConfigureAwait(false);
                _hostMonitorCancellation?.Dispose();
                _hostMonitorCancellation = null;
                _hostMonitorTask = Task.CompletedTask;
                lock (_projectGate)
                {
                    if (newHostProcess || processId == 0)
                    {
                        _hostSessionsClosing = false;
                        _hostSessions.Clear();
                        _restartProjectIdentifier = null;
                    }
                    if (processId > 0 && clearProjectIdentifier)
                    {
                        _hostSessions.Clear();
                        _restartProjectIdentifier = null;
                    }
                    else if (processId > 0 && !string.IsNullOrWhiteSpace(projectIdentifier))
                    {
                        _hostSessions.Clear();
                        _restartProjectIdentifier = projectIdentifier;
                    }
                    if (newHostProcess || !string.IsNullOrWhiteSpace(appUserModelId)) _appUserModelId = appUserModelId;
                    if (newHostProcess || !string.IsNullOrWhiteSpace(executablePath)) _executablePath = executablePath;
                    _hostProcessId = processId;
                }
                if (processId > 0)
                {
                    _hostMonitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                    _hostMonitorTask = WatchHostProcessAsync(processId, this, _hostMonitorCancellation.Token);
                }
            }
            finally { _hostMonitorGate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await _hostMonitorGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _hostMonitorCancellation?.Cancel();
                await _hostMonitorTask.ConfigureAwait(false);
                _hostMonitorCancellation?.Dispose();
                _hostMonitorCancellation = null;
            }
            finally
            {
                _hostMonitorGate.Release();
                _hostMonitorGate.Dispose();
                _hostSessionGate.Dispose();
            }
        }

        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            try
            {
                switch ((DaemonOperation)request.OperationCode)
                {
                    case DaemonOperation.GetServerInfo:
                        return Reply(request, new DaemonServerInfo
                        {
                            ProtocolVersion = descriptor.ProtocolVersion,
                            ServerId = descriptor.ServerId,
                            DisplayName = descriptor.DisplayName,
                            SessionCount = sessions.SessionCount,
                            SupportsLocalProjectPaths = true,
                        });
                    case DaemonOperation.ProjectManagement:
                        var project = RenderRpcSerializer.Deserialize<DaemonProjectRequest>(request.Payload);
                        var projectOperation = (ProjectManagementOperation)project.OperationCode;
                        var opensProjectSession = projectOperation is ProjectManagementOperation.OpenProjectSession or ProjectManagementOperation.OpenEditingSession;
                        var opensManagedSession = opensProjectSession || projectOperation == ProjectManagementOperation.OpenRenderSession;
                        var projectRequest = opensProjectSession
                            ? RenderRpcSerializer.Deserialize<ProjectManagementRequest>(project.Payload)
                            : null;
                        if (opensManagedSession) await _hostSessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            if (opensManagedSession)
                            {
                                lock (_projectGate)
                                    if (_hostSessionsClosing)
                                        return Error(request, RenderErrorCode.Canceled, "The GUI host exited before the project session could be opened.");
                            }
                            var projectId = projectRequest is null ? null : await ResolveProjectIdAsync(projectRequest, cancellationToken).ConfigureAwait(false);
                            var projectResponse = await sessions.DispatchAsync(new RenderRequestEnvelope
                            {
                                RequestId = request.RequestId,
                                ClientId = request.ClientId,
                                ConnectionId = request.ConnectionId,
                                ProtocolVersion = request.ProtocolVersion,
                                OperationCode = project.OperationCode,
                                Payload = project.Payload,
                            }, cancellationToken).ConfigureAwait(false);
                            if (projectResponse.Error is null && opensManagedSession)
                            {
                                var opened = RenderRpcSerializer.Deserialize<ManagedProjectSessionInfo>(projectResponse.Payload);
                                if (opened.Role == EditingSessionRole.Owner)
                                {
                                    lock (_projectGate)
                                    {
                                        if (projectRequest?.OpenMode == ProjectOpenMode.TakeoverOwner && projectId is not null)
                                        {
                                            foreach (var staleId in _hostSessions.Where(kv => string.Equals(kv.Value.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToArray())
                                                _hostSessions.Remove(staleId);
                                        }
                                        _hostSessions[opened.SessionId] = (projectId, opened.Token);
                                        if (projectId is not null) _restartProjectIdentifier = $"local@{projectId}";
                                    }
                                }
                            }
                            return Wrap(request, projectResponse);
                        }
                        finally
                        {
                            if (opensManagedSession) _hostSessionGate.Release();
                        }
                    case DaemonOperation.SessionRpc:
                        var session = RenderRpcSerializer.Deserialize<DaemonSessionRequest>(request.Payload);
                        var inner = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(session.Envelope);
                        inner.RequestId = request.RequestId;
                        inner.ClientId = request.ClientId;
                        inner.ConnectionId = request.ConnectionId;
                        if ((DaemonSessionChannel)session.Channel == DaemonSessionChannel.Control)
                        {
                            var response = await sessions.DispatchSessionAsync(session.SessionId, session.Token, inner).ConfigureAwait(false);
                            if (inner.OperationCode == (int)ProjectManagementOperation.CloseProjectSession && response.Error is null)
                            {
                                lock (_projectGate)
                                {
                                    if (_hostSessions.Remove(session.SessionId, out var closedSession)
                                        && closedSession.ProjectId is { } closedProjectId
                                        && _restartProjectIdentifier == $"local@{closedProjectId}")
                                        _restartProjectIdentifier = _hostSessions.Values
                                            .Select(s => s.ProjectId)
                                            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) is { } nextProjectId
                                            ? $"local@{nextProjectId}" : null;
                                }
                            }
                            return Wrap(request, response);
                        }
                        using (var use = sessions.Acquire(session.SessionId, session.Token, out var code))
                        {
                            if (use is null) return Wrap(request, ManagedProjectSessions.RouteError(inner, code));
                            IRpcDispatcher? dispatcher = (DaemonSessionChannel)session.Channel switch
                            {
                                DaemonSessionChannel.Editing => use.Editing,
                                DaemonSessionChannel.Render => use.Rendering,
                                _ => null,
                            };
                            if (dispatcher is null) return Wrap(request, Error(inner, RenderErrorCode.Unsupported, "This project session has no rendering channel."));
                            if ((DaemonSessionChannel)session.Channel == DaemonSessionChannel.Editing
                                && inner.OperationCode == (int)EditingOperation.GetRenderProjectState)
                            {
                                var state = RenderRpcSerializer.Deserialize<RenderProjectStateRequest>(inner.Payload);
                                state.PreferLocalMedia = true;
                                inner.Payload = RenderRpcSerializer.Serialize(state);
                            }
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, use.CancellationToken);
                            return Wrap(request, await dispatcher.DispatchAsync(inner, linked.Token).ConfigureAwait(false));
                        }
                    case DaemonOperation.Shutdown:
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(200).ConfigureAwait(false);
                            shutdown();
                        });
                        return Reply(request, new EmptyResponse());
                    case DaemonOperation.SetHostProcess:
                        var host = RenderRpcSerializer.Deserialize<DaemonHostProcessRequest>(request.Payload);
                        if (host.ProcessId < 0) return Error(request, RenderErrorCode.InvalidRequest, "Host process ID cannot be negative.");
                        await SetHostProcessAsync(host.ProcessId, host.ProjectIdentifier, host.AppUserModelId, host.ExecutablePath,
                            host.ClearProjectIdentifier).ConfigureAwait(false);
                        return Reply(request, new EmptyResponse());
                    default:
                        return Error(request, RenderErrorCode.Unsupported, "Unsupported daemon operation.");
                }
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested) Logger.Log(ex, "Local daemon request failed");
                return Failure(request, ex);
            }
        }

        private async Task<string?> ResolveProjectIdAsync(ProjectManagementRequest request, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(request.ProjectId)) return request.ProjectId;
            if (string.IsNullOrWhiteSpace(request.LocalPath)) return null;
            try
            {
                var readRequest = ProjectManagementClient.CreateRequest(ProjectManagementOperation.ReadProject, request);
                var response = await _projectManagement.DispatchAsync(readRequest, ct).ConfigureAwait(false);
                if (response.Error is not null)
                {
                    Logger.Log($"Cannot resolve restart project ID: {response.Error.Message}", "warning");
                    return null;
                }
                var entry = RenderRpcSerializer.Deserialize<ProjectCatalogEntry>(response.Payload);
                return string.IsNullOrWhiteSpace(entry.Id) ? null : entry.Id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Log(ex, "Resolve restart project ID");
                return null;
            }
        }

        private static RenderResponseEnvelope Wrap(RenderRequestEnvelope request, RenderResponseEnvelope response) => new()
        {
            RequestId = request.RequestId,
            Payload = RenderRpcSerializer.Serialize(response),
        };
    }
}
