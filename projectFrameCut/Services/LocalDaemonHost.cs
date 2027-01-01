using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Setting.SettingManager;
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
#if DEBUG && WINDOWS
                using var deploymentWatcher = DebugDeploymentShutdownWatcher.TryCreate(lifetime.Cancel);
#endif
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

    private static bool IsForcedExitCode(int exitCode)
    {
        var code = unchecked((uint)exitCode);
        if (OperatingSystem.IsWindows())
        {
            return code is 0xFFFFFFFFu // TerminateProcess / Process.Kill / Task Manager End Task
                or 0xC000013Au // STATUS_CONTROL_C_EXIT (Ctrl+C / console close)
                or 0x40010004u // DBG_TERMINATE_PROCESS (debugger stop)
                or 0x40010003u; // DBG_TERMINATE_THREAD
        }

        // POSIX signal exit codes (128 + signal)
        return code is 0xFFFFFFFFu
            or 129u // SIGHUP
            or 130u // SIGINT
            or 137u // SIGKILL
            or 143u; // SIGTERM
    }

    private static async Task WatchHostProcessAsync(int hostProcessId, DaemonDispatcher dispatcher, CancellationToken ct)
    {
        try
        {
            using var host = System.Diagnostics.Process.GetProcessById(hostProcessId);
            await host.WaitForExitAsync(ct).ConfigureAwait(false);
            var exitCode = host.ExitCode;
            var restartTarget = dispatcher.RestartTarget;
            var crashRestartDisabled = dispatcher.CrashRestartDisabled
                || SettingsManager.IsBoolSettingTrue("General_NoRebootAfterCrash");
            await dispatcher.CloseHostSessionsAsync().ConfigureAwait(false);
            if (IsForcedExitCode(exitCode))
            {
                if (crashRestartDisabled)
                {
                    Logger.Log($"GUI host {hostProcessId} was forcefully terminated (exit code 0x{unchecked((uint)exitCode):X8}) and crash auto-restart is disabled; shutting down local daemon.");
                    dispatcher.RequestShutdown();
                    return;
                }

                Logger.Log($"GUI host {hostProcessId} exited with code 0x{unchecked((uint)exitCode):X8}; skipping crash restart.");
                return;
            }

            if (exitCode == 0)
            {
                Logger.Log($"GUI host {hostProcessId} exited with code {exitCode}; skipping crash restart.");
                return;
            }

            if (crashRestartDisabled)
            {
                Logger.Log($"GUI host {hostProcessId} exited with code 0x{unchecked((uint)exitCode):X8}; crash auto-restart is disabled.");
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
        private bool _crashRestartDisabled;
        private string? _restartProjectIdentifier;
        private string _appUserModelId = "";
        private string _executablePath = "";

        public bool CrashRestartDisabled
        {
            get { lock (_projectGate) return _crashRestartDisabled; }
        }

        public void RequestShutdown()
        {
            try { shutdown(); }
            catch (ObjectDisposedException) { }
        }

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
            bool clearProjectIdentifier = false, bool crashRestartDisabled = false)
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
                    _crashRestartDisabled = crashRestartDisabled;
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
                            host.ClearProjectIdentifier, host.CrashRestartDisabled).ConfigureAwait(false);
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

#if DEBUG && WINDOWS
    /// <summary>
    /// Debug-only helper that shuts the local daemon down when Visual Studio or the AppX deployment
    /// service begins updating the application layout, so loaded binaries do not block deployment.
    /// </summary>
    private sealed class DebugDeploymentShutdownWatcher : IDisposable
    {
        private const string AppXDeploymentChannel = "Microsoft-Windows-AppXDeploymentServer/Operational";
        private const string AppXDeploymentQuery =
            "*[System[(EventID=603 or EventID=607 or EventID=613 or EventID=617 or EventID=628 or EventID=651 or EventID=854 or EventID=855)]]";
        private const uint EvtSubscribeToFutureEvents = 1;
        private const int EvtSubscribeActionDeliver = 1;
        private const uint EvtRenderEventXml = 1;

        private static readonly HashSet<string> DeploymentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".dll",
            ".exe",
            ".pdb",
            ".pri",
            ".xbf",
            ".resw",
            ".appxrecipe",
            ".msix",
            ".appx",
            ".appxbundle",
        };

        private static readonly HashSet<string> DeploymentFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "AppxManifest.xml",
            "vs.appxrecipe",
            "projectFrameCut.deps.json",
            "projectFrameCut.runtimeconfig.json",
        };

        private readonly Action _onTriggered;
        private readonly long _ignoreBeforeTicks;
        private readonly string? _packageFamilyName;
        private readonly string? _workersDirectory;
        private readonly FileSystemWatcher? _fileWatcher;
        private readonly EvtSubscribeCallback? _eventCallback;
        private nint _eventSubscription;
        private int _triggered;
        private int _disposed;

        private delegate uint EvtSubscribeCallback(int action, nint userContext, nint hEvent);

        [System.Runtime.InteropServices.DllImport("wevtapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern nint EvtSubscribe(
            nint session,
            nint signalEvent,
            string channelPath,
            string query,
            nint bookmark,
            nint context,
            EvtSubscribeCallback callback,
            uint flags);

        [System.Runtime.InteropServices.DllImport("wevtapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool EvtRender(
            nint context,
            nint fragment,
            uint flags,
            uint bufferSize,
            System.Text.StringBuilder? buffer,
            out uint bufferUsed,
            out uint propertyCount);

        [System.Runtime.InteropServices.DllImport("wevtapi.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool EvtClose(nint handle);

        public static DebugDeploymentShutdownWatcher? TryCreate(Action onTriggered)
        {
            try
            {
                return new DebugDeploymentShutdownWatcher(onTriggered);
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "DEBUG: Failed to initialize deployment shutdown watcher");
                return null;
            }
        }

        private DebugDeploymentShutdownWatcher(Action onTriggered)
        {
            _onTriggered = onTriggered;
            _ignoreBeforeTicks = Environment.TickCount64 + 1000;

            var assemblyPath = typeof(LocalDaemonHost).Assembly.Location;
            var layoutDirectory = string.IsNullOrWhiteSpace(assemblyPath)
                ? null
                : Path.GetDirectoryName(Path.GetFullPath(assemblyPath));

            if (!string.IsNullOrWhiteSpace(layoutDirectory)
                && Directory.Exists(layoutDirectory)
                && !IsWindowsAppsDirectory(layoutDirectory))
            {
                _workersDirectory = Path.Combine(layoutDirectory, "workers") + Path.DirectorySeparatorChar;
                _fileWatcher = new FileSystemWatcher(layoutDirectory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                _fileWatcher.Changed += OnFileChanged;
                _fileWatcher.Created += OnFileChanged;
                _fileWatcher.Deleted += OnFileChanged;
                _fileWatcher.Renamed += OnFileRenamed;
                _fileWatcher.Error += (_, e) => Logger.Log(e.GetException(), "DEBUG: Deployment FileSystemWatcher error");
                _fileWatcher.EnableRaisingEvents = true;
                Logger.Log($"DEBUG: Watching layout directory for deployment changes: {layoutDirectory}");
            }

            if (WinUI.App.IsPackaged())
            {
                try
                {
                    _packageFamilyName = WinUI.App.GetPackageFamilyName();
                    if (!string.IsNullOrWhiteSpace(_packageFamilyName))
                    {
                        _eventCallback = OnAppXDeploymentEvent;
                        _eventSubscription = EvtSubscribe(
                            0,
                            0,
                            AppXDeploymentChannel,
                            AppXDeploymentQuery,
                            0,
                            0,
                            _eventCallback,
                            EvtSubscribeToFutureEvents);
                        if (_eventSubscription == 0)
                        {
                            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                            Logger.Log($"DEBUG: Could not subscribe to '{AppXDeploymentChannel}' (Win32 error {error}); relying on file watcher.", "warning");
                        }
                        else
                        {
                            Logger.Log($"DEBUG: Subscribed to '{AppXDeploymentChannel}' for package '{_packageFamilyName}'.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "DEBUG: Failed to subscribe to AppX deployment event log");
                }
            }
        }

        private static bool IsWindowsAppsDirectory(string path) =>
            path.Contains($"{Path.DirectorySeparatorChar}WindowsApps{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith($"{Path.DirectorySeparatorChar}WindowsApps", StringComparison.OrdinalIgnoreCase);

        private void OnFileChanged(object sender, FileSystemEventArgs e)
        {
            if (Environment.TickCount64 < _ignoreBeforeTicks) return;
            if (!IsDeploymentRelevantPath(e.FullPath)) return;
            TriggerShutdown($"Detected layout file {e.ChangeType}: '{e.FullPath}'");
        }

        private void OnFileRenamed(object sender, RenamedEventArgs e)
        {
            if (Environment.TickCount64 < _ignoreBeforeTicks) return;
            if (!IsDeploymentRelevantPath(e.FullPath) && !IsDeploymentRelevantPath(e.OldFullPath)) return;
            TriggerShutdown($"Detected layout file rename: '{e.OldFullPath}' -> '{e.FullPath}'");
        }

        private bool IsDeploymentRelevantPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            if (_workersDirectory is not null && fullPath.StartsWith(_workersDirectory, StringComparison.OrdinalIgnoreCase))
                return true;
            var fileName = Path.GetFileName(fullPath);
            if (DeploymentFileNames.Contains(fileName)) return true;
            var extension = Path.GetExtension(fileName);
            return DeploymentExtensions.Contains(extension);
        }

        private uint OnAppXDeploymentEvent(int action, nint userContext, nint hEvent)
        {
            if (action != EvtSubscribeActionDeliver || hEvent == 0 || Volatile.Read(ref _triggered) != 0)
                return 0;
            if (string.IsNullOrWhiteSpace(_packageFamilyName))
                return 0;

            try
            {
                var xml = RenderEventXml(hEvent);
                if (!string.IsNullOrEmpty(xml) && xml.Contains(_packageFamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    TriggerShutdown($"Detected AppX deployment event for '{_packageFamilyName}'");
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "DEBUG: Failed to inspect AppX deployment event");
            }
            return 0;
        }

        private static string? RenderEventXml(nint hEvent)
        {
            EvtRender(0, hEvent, EvtRenderEventXml, 0, null, out var bufferUsed, out _);
            if (bufferUsed == 0 || bufferUsed > 256 * 1024) return null;
            var buffer = new System.Text.StringBuilder((int)(bufferUsed / sizeof(char)) + 1);
            return EvtRender(0, hEvent, EvtRenderEventXml, bufferUsed, buffer, out _, out _)
                ? buffer.ToString()
                : null;
        }

        private void TriggerShutdown(string reason)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Interlocked.Exchange(ref _triggered, 1) != 0) return;
            Logger.Log($"DEBUG: {reason}; shutting down local daemon to release deployment file locks.");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _onTriggered(); }
                catch (Exception ex) { Logger.Log(ex, "DEBUG: Trigger local daemon shutdown failed"); }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_fileWatcher is not null)
            {
                _fileWatcher.EnableRaisingEvents = false;
                _fileWatcher.Dispose();
            }
            var subscription = Interlocked.Exchange(ref _eventSubscription, 0);
            if (subscription != 0)
            {
                EvtClose(subscription);
            }
        }
    }
#endif
}
