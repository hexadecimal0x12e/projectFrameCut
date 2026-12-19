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
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                lifetime.Cancel();
            };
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
                if (hostProcessId is > 0) await dispatcher.SetHostProcessAsync(hostProcessId.Value).ConfigureAwait(false);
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
            if (exitCode == 0 || exitCode == -1)
            {
                Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}; skipping crash restart.");
                return;
            }

            var projectId = dispatcher.RestartProjectId;
            if (string.IsNullOrWhiteSpace(projectId))
            {
                Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}, but no active project ID was recorded.", "warning");
                return;
            }

            Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}; restarting local project {projectId}.");
            if (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "pjfc:",
                    Arguments = $"\"local@{projectId}\" --fromCrashHandler --noSplash",
                    UseShellExecute = true,
                }) is null)
                Logger.Log($"Failed to start the projectFrameCut protocol target for project {projectId}.", "error");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Monitor GUI host process {hostProcessId} for crash restart");
        }
    }

    private sealed class DaemonDispatcher(ManagedProjectSessions sessions, DaemonDescriptor descriptor, Action shutdown, string projectsRoot,
        CancellationToken lifetimeToken) : IRpcDispatcher, IAsyncDisposable
    {
        private readonly ProjectManagementService _projectManagement = new(projectsRoot);
        private readonly object _projectGate = new();
        private readonly SemaphoreSlim _hostMonitorGate = new(1, 1);
        private readonly Dictionary<Guid, string> _sessionProjectIds = [];
        private CancellationTokenSource? _hostMonitorCancellation;
        private Task _hostMonitorTask = Task.CompletedTask;
        private string? _restartProjectId;

        public string? RestartProjectId
        {
            get { lock (_projectGate) return _restartProjectId; }
        }

        public async Task SetHostProcessAsync(int processId)
        {
            if (processId < 0) throw new ArgumentOutOfRangeException(nameof(processId));
            await _hostMonitorGate.WaitAsync(lifetimeToken).ConfigureAwait(false);
            try
            {
                _hostMonitorCancellation?.Cancel();
                await _hostMonitorTask.ConfigureAwait(false);
                _hostMonitorCancellation?.Dispose();
                _hostMonitorCancellation = null;
                _hostMonitorTask = Task.CompletedTask;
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
                        var projectRequest = projectOperation is ProjectManagementOperation.OpenProjectSession or ProjectManagementOperation.OpenEditingSession
                            ? RenderRpcSerializer.Deserialize<ProjectManagementRequest>(project.Payload)
                            : null;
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
                        if (projectResponse.Error is null && projectId is not null)
                        {
                            var opened = RenderRpcSerializer.Deserialize<ManagedProjectSessionInfo>(projectResponse.Payload);
                            lock (_projectGate)
                            {
                                _sessionProjectIds[opened.SessionId] = projectId;
                                _restartProjectId = projectId;
                            }
                        }
                        return Wrap(request, projectResponse);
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
                                    _sessionProjectIds.Remove(session.SessionId);
                                    _restartProjectId = _sessionProjectIds.Values.FirstOrDefault();
                                }
                            }
                            return Wrap(request, response);
                        }
                        using (var use = sessions.Acquire(session.SessionId, session.Token, out var code))
                        {
                            if (use is null) return Wrap(request, ManagedProjectSessions.RouteError(inner, code));
                            IRpcDispatcher? dispatcher = (DaemonSessionChannel)session.Channel switch
                            {
                                DaemonSessionChannel.Editing => use.Workers.Editing,
                                DaemonSessionChannel.Render => use.Workers.Rendering,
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
                        await SetHostProcessAsync(host.ProcessId).ConfigureAwait(false);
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
