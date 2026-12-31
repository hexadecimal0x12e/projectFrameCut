using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.HwAccelEngine;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectManagementService;

namespace projectFrameCut;

#pragma warning disable IDE1006 // brand name 
internal sealed class projectFrameCutServer : IManagedProjectWorkers
#pragma warning restore IDE1006 
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _rendererGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _rendererAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorkerProcess? _editingProcess;
    private WorkerProcess? _renderProcess;
    private EditingClient? _editingClient;
    private NamedPipeRenderClientTransport? _renderTransport;
    private EditingPipeEndpoint? _readerEndpoint;
    private Task? _watchTask;
    private string? _uploadDirectory;
    private string _root = "", _canonicalRoot = "", _userDataRoot = "", _appDataRoot = "", _projectName = "", _cacheRoot = "";
    private string? _allowed, _ffmpegRoot;
    private bool _startRenderer, _allowLocalFiles;
    private Guid _editingSessionId;
    private long _editingRevisionFloor;
    private OpenEditingProjectResponse? _openResult;
    private int _disposing;

    public IRpcDispatcher Editing { get; private set; } = null!;
    public IRpcDispatcher? Rendering { get; private set; }
    public Task Exited => _exited.Task;
    public static bool RedirectWorkerLog { get; set; }

    public static async Task<IManagedProjectWorkers> StartAsync(string root, bool startRenderer, string userDataRoot, string appDataRoot,
        string? allowed, string? ffmpegRoot, CancellationToken ct, bool allowLocalFiles = false)
    {
        var workers = new projectFrameCutServer
        {
            _root = root, _userDataRoot = userDataRoot, _appDataRoot = appDataRoot, _allowed = allowed,
            _ffmpegRoot = ffmpegRoot, _startRenderer = startRenderer, _allowLocalFiles = allowLocalFiles,
            _projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
        };
        workers.Editing = new EditingDispatcher(workers);
        if (startRenderer) workers.Rendering = new RenderDispatcher(workers);
        try
        {
            workers.Install(await workers.StartGroupAsync(resume: false, ct).ConfigureAwait(false));
            workers._ready.TrySetResult();
            workers._watchTask = Task.Run(workers.WatchAsync, CancellationToken.None);
            return workers;
        }
        catch
        {
            try { await workers.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Clean project workers after startup failure"); }
            throw;
        }
    }

    private sealed record WorkerGroup(WorkerProcess EditingProcess, EditingClient EditingClient, WorkerProcess? RenderProcess,
        NamedPipeRenderClientTransport? RenderTransport, string Root, string UploadDirectory, Guid SessionId,
        EditingPipeEndpoint ReaderEndpoint, string CacheRoot, OpenEditingProjectResponse OpenResult);

    private void Install(WorkerGroup group)
    {
        lock (_gate)
        {
            _editingProcess = group.EditingProcess;
            _editingClient = group.EditingClient;
            _renderProcess = group.RenderProcess;
            _renderTransport = group.RenderTransport;
            _canonicalRoot = group.Root;
            _uploadDirectory = group.UploadDirectory;
            _editingSessionId = group.SessionId;
            _readerEndpoint = group.ReaderEndpoint;
            _cacheRoot = group.CacheRoot;
            _openResult = group.OpenResult;
        }
    }

    public OpenEditingProjectResponse? OpenResult
    {
        get { lock (_gate) return _openResult; }
    }

    public async Task<OpenEditingProjectResponse> ConfirmRecoveryAsync(bool useSavedTimeline, Guid recoverySnapshotId, CancellationToken ct = default)
    {
        EditingClient client;
        string root;
        Guid sessionId;
        long resumeRevision;
        lock (_gate)
        {
            client = _editingClient ?? throw new InvalidOperationException("The editing RPC worker is not running.");
            root = _canonicalRoot;
            sessionId = _editingSessionId;
            resumeRevision = NextResumeRevision();
        }
        var opened = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root,
            ConfirmRecovery = true,
            UseSavedTimeline = useSavedTimeline,
            RecoverySnapshotId = recoverySnapshotId,
            ResumeSessionId = sessionId,
            ResumeRevision = resumeRevision,
            HistoryMemoryCacheCapacity = EditingRpcBootstrap.ReadConfiguredHistoryCacheCapacity()
        }, ct).ConfigureAwait(false);
        _editingRevisionFloor = Math.Max(_editingRevisionFloor, opened.State.Version.Revision);
        lock (_gate) _openResult = opened;
        return opened;
    }

    private async Task<WorkerGroup> StartGroupAsync(bool resume, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N");
        EditingPipeEndpoint Endpoint(string name) => new($"pjfc-{name}-{id}", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var gui = Endpoint("edit");
        var reader = Endpoint("state");
        var renderer = Endpoint("render");
        WorkerProcess? editingProcess = null, renderProcess = null;
        EditingClient? editingClient = null;
        NamedPipeRenderClientTransport? renderTransport = null;
        try
        {
            var editingArgs = new List<string>
            {
                $"--projectRoot={_root}", $"--dataRoot={_appDataRoot}", $"--userDataRoot={_userDataRoot}", "--readOnlyRenderPipe"
            };
            if (_allowLocalFiles) editingArgs.Add("--allowLocalFiles");
            editingProcess = StartProcess("editing", "editing_server", "Editing", _projectName, gui, reader, _ffmpegRoot, [.. editingArgs]);
            var transport = new NamedPipeRenderClientTransport(gui.PipeName, gui.Token, "managed-editing");
            editingClient = new(transport, "managed-editing");
            var open = new OpenEditingProjectRequest
            {
                ProjectRoot = resume && _canonicalRoot.Length > 0 ? _canonicalRoot : _root,
                HistoryMemoryCacheCapacity = EditingRpcBootstrap.ReadConfiguredHistoryCacheCapacity()
            };
            if (resume && _editingSessionId != Guid.Empty)
            {
                open.ResumeSessionId = _editingSessionId;
                open.ResumeRevision = NextResumeRevision();
            }
            var opened = await AwaitReadyAsync(() => editingClient.OpenProjectAsync(open, ct), editingProcess, ct).ConfigureAwait(false);
            _editingRevisionFloor = Math.Max(_editingRevisionFloor, opened.State.Version.Revision);
            string cacheRoot = ProjectCachePaths.Initialize(opened.State.ProjectRoot);
            if (!string.Equals(cacheRoot, ProjectCachePaths.GetConfiguredRoot(opened.State.ProjectRoot),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                cacheRoot = string.Empty;
            string uploadDirectory = Path.Combine(opened.State.ProjectRoot, ".projectFrameCut-uploads",
                opened.State.Version.SessionId.ToString("N"));
            if (!_startRenderer)
                return new(editingProcess, editingClient, null, null, opened.State.ProjectRoot, uploadDirectory, opened.State.Version.SessionId, reader, cacheRoot, opened);

            renderProcess = StartProcess("render", "managed_render_server", "Rendering", _projectName, renderer, reader, _ffmpegRoot,
                $"--projectRoot={opened.State.ProjectRoot}", $"--dataRoot={_appDataRoot}", $"--userDataRoot={_userDataRoot}",
                $"--allowExternalSources={_allowed}", $"--projectCacheDirectory={cacheRoot}");
            CLIProgram.WriteServerStatus($"[Headless] Started Rendering worker (PID {renderProcess.Process.Id}) for '{_root}'. Waiting for RPC readiness.");
            renderTransport = new(renderer.PipeName, renderer.Token, "managed-render");
            var ready = await AwaitReadyAsync(() => renderTransport.SendAsync(new()
            {
                RequestId = Guid.NewGuid(), ClientId = "managed-render", Operation = RenderOperation.GetCapabilities
            }, ct), renderProcess, ct, editingProcess).ConfigureAwait(false);
            ProjectManagementClient.ThrowIfError(ready);
            return new(editingProcess, editingClient, renderProcess, renderTransport, opened.State.ProjectRoot, uploadDirectory,
                opened.State.Version.SessionId, reader, cacheRoot, opened);
        }
        catch
        {
            try { if (renderTransport is not null) await renderTransport.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Dispose managed render transport after startup failure"); }
            try { if (editingClient is not null) await editingClient.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Dispose managed editing transport after startup failure"); }
            try { await StopAsync(renderProcess?.Process).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Stop managed render worker after startup failure"); }
            try { await StopAsync(editingProcess?.Process).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Stop managed editing worker after startup failure"); }
            throw;
        }
    }

    private long NextResumeRevision()
        => _editingRevisionFloor = Math.Max(DateTime.UtcNow.Ticks, _editingRevisionFloor + 1_000_000_000L);

    public async Task EnsureRendererAsync(CancellationToken ct = default)
    {
        if (Rendering is not null) return;
        await _rendererGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Rendering is not null) return;
            WorkerProcess? editing;
            EditingPipeEndpoint? reader;
            string canonicalRoot, cacheRoot;
            lock (_gate)
            {
                editing = _editingProcess;
                reader = _readerEndpoint;
                canonicalRoot = _canonicalRoot;
                cacheRoot = _cacheRoot;
            }
            if (editing is null || reader is null || string.IsNullOrWhiteSpace(canonicalRoot))
                throw new InvalidOperationException("The editing worker is not running.");

            var rendererEndpoint = new EditingPipeEndpoint($"pjfc-render-{Guid.NewGuid():N}", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            WorkerProcess? renderProcess = null;
            NamedPipeRenderClientTransport? renderTransport = null;
            try
            {
                renderProcess = StartProcess("render", "managed_render_server", "Rendering", _projectName, rendererEndpoint, reader, _ffmpegRoot,
                    $"--projectRoot={canonicalRoot}", $"--dataRoot={_appDataRoot}", $"--userDataRoot={_userDataRoot}",
                    $"--allowExternalSources={_allowed}", $"--projectCacheDirectory={cacheRoot}");
                CLIProgram.WriteServerStatus($"[Headless] Started Rendering worker (PID {renderProcess.Process.Id}) for '{_root}'. Waiting for RPC readiness.");
                renderTransport = new(rendererEndpoint.PipeName, rendererEndpoint.Token, "managed-render");
                var ready = await AwaitReadyAsync(() => renderTransport.SendAsync(new()
                {
                    RequestId = Guid.NewGuid(), ClientId = "managed-render", Operation = RenderOperation.GetCapabilities
                }, ct), renderProcess, ct, editing).ConfigureAwait(false);
                ProjectManagementClient.ThrowIfError(ready);
                TaskCompletionSource attachSignal;
                lock (_gate)
                {
                    _startRenderer = true;
                    _renderProcess = renderProcess;
                    _renderTransport = renderTransport;
                    Rendering = new RenderDispatcher(this);
                    attachSignal = _rendererAttached;
                    _rendererAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                attachSignal.TrySetResult();
            }
            catch
            {
                try { if (renderTransport is not null) await renderTransport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Dispose lazy managed render transport after startup failure"); }
                try { await StopAsync(renderProcess?.Process).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Stop lazy managed render worker after startup failure"); }
                throw;
            }
        }
        finally { _rendererGate.Release(); }
    }

    public Task<(IRpcDispatcher Dispatcher, IAsyncDisposable? Connection)> ConnectEditingSessionAsync(
        CreateEditingSessionResponse session, string clientId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.PipeName) || string.IsNullOrWhiteSpace(session.Token))
            throw new InvalidOperationException("The editing session did not provide a pipe endpoint.");
        var transport = new NamedPipeRenderClientTransport(session.PipeName, session.Token, clientId);
        var client = new EditingClient(transport, clientId);
        return Task.FromResult<(IRpcDispatcher, IAsyncDisposable?)>((new ChildEditingDispatcher(client), client));
    }

    private async Task WatchAsync()
    {
        var ct = _lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            WorkerProcess? editing, render;
            Task attachTask;
            lock (_gate) { editing = _editingProcess; render = _renderProcess; attachTask = _rendererAttached.Task; }
            if (editing is null) return;
            Task exited;
            try
            {
                exited = render is null
                    ? await Task.WhenAny(editing.Exited, attachTask).WaitAsync(ct).ConfigureAwait(false)
                    : await Task.WhenAny(editing.Exited, render.Exited).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            if (ct.IsCancellationRequested) return;
            if (render is null && ReferenceEquals(exited, attachTask)) continue;
            string role = render is not null && ReferenceEquals(exited, render.Exited) ? "rendering" : "editing";
            Logger.Log($"The managed {role} worker exited unexpectedly; restarting the project workers.", "warn");
            try { await RecoverAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Logger.Log(ex, "Restart managed project workers");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        TaskCompletionSource pending;
        lock (_gate) { pending = _ready = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        try
        {
            int attempt = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await StopCurrentAsync(closeProject: false).ConfigureAwait(false);
                    Install(await StartGroupAsync(resume: true, ct).ConfigureAwait(false));
                    pending.TrySetResult();
                    Logger.Log("Managed project workers restarted and the editing session resumed.");
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Restart managed project workers");
                    var delay = TimeSpan.FromMilliseconds(Math.Min(30000, 1000L << Math.Min(attempt++, 4)));
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            pending.TrySetCanceled(ct);
            throw;
        }
    }

    private async ValueTask<RenderResponseEnvelope> SendEditingAsync(RenderRequestEnvelope request, CancellationToken ct)
    {
        Task ready;
        lock (_gate) ready = _ready.Task;
        await ready.WaitAsync(ct).ConfigureAwait(false);
        EditingClient? client;
        lock (_gate) client = _editingClient;
        if (client is null) throw new InvalidOperationException("The editing RPC worker is not running.");
        return await client.DispatchAsync(request, ct).ConfigureAwait(false);
    }

    private async ValueTask<RenderResponseEnvelope> SendRenderingAsync(RenderRequestEnvelope request, CancellationToken ct)
    {
        Task ready;
        lock (_gate) ready = _ready.Task;
        await ready.WaitAsync(ct).ConfigureAwait(false);
        NamedPipeRenderClientTransport? transport;
        lock (_gate) transport = _renderTransport;
        if (transport is null) throw new InvalidOperationException("The rendering RPC worker is not running.");
        return await transport.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task<T> AwaitReadyAsync<T>(Func<ValueTask<T>> send, WorkerProcess worker, CancellationToken ct, WorkerProcess? dependency = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (worker.Exited.IsCompleted) throw worker.StartupFailure();
            if (dependency?.Exited.IsCompleted == true) throw dependency.StartupFailure();
            try { return await send().ConfigureAwait(false); }
            catch (RenderPipeException) when (!ct.IsCancellationRequested) { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static WorkerProcess StartProcess(string worker, string command, string role, string projectName, EditingPipeEndpoint primary,
        EditingPipeEndpoint reader, string? ffmpegRoot, params string[] args)
    {
        var executable = CliProcessLauncher.GetExecutableCandidates(worker).FirstOrDefault()
            ?? throw new InvalidOperationException("Cannot locate the headless executable.");
        var info = CliProcessLauncher.CreateStartInfo(executable, noConsole: true);
        info.ArgumentList.Add(command);
        info.ArgumentList.Add($"--guiPipe={primary.PipeName}");
        info.ArgumentList.Add($"--renderPipe={reader.PipeName}");
        info.ArgumentList.Add($"--parentPid={Environment.ProcessId}");
#if WINDOWS
        info.ArgumentList.Add("--forceRouteToCLI");
        info.ArgumentList.Add("--workerMode");
#endif
        if (RedirectWorkerLog)
        {
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.ArgumentList.Add($"--consoleLog");
        }
        if (MyLoggerExtensions.LoggingDiagnosticInfo) info.ArgumentList.Add($"--logDiagnostic");
        info.Environment["PJFC_MANAGED_GUI_TOKEN"] = primary.Token;
        info.Environment["PJFC_MANAGED_RENDER_TOKEN"] = reader.Token;
        info.Environment[ProjectCachePaths.EnvironmentKey] = ProjectCachePaths.RedirectRoot;
        if (!string.IsNullOrWhiteSpace(ffmpegRoot)) info.ArgumentList.Add($"--ffmpegRoot={ffmpegRoot}");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new IOException("Cannot start the project worker.");
        try
        {
            return new WorkerProcess(process, role, projectName);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private sealed class WorkerProcess
    {
        private readonly string _role;
        private readonly string _projectName;
        private string? _firstError;
        public Process Process { get; }
        public Task Exited { get; }

        public WorkerProcess(Process process, string role, string projectName)
        {
            Process = process;
            _role = role;
            _projectName = projectName;
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                Interlocked.CompareExchange(ref _firstError, e.Data[..Math.Min(e.Data.Length, 1024)], null);
                Logger.Log(e.Data, "error");
                if (RedirectWorkerLog) Console.Error.WriteLine($"[{_projectName} {_role}] {e.Data}");
            };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null) Console.Out.WriteLine($"[{_projectName} {_role}] {e.Data}");
            };
            if (process.StartInfo.RedirectStandardOutput) process.BeginOutputReadLine();
            if (process.StartInfo.RedirectStandardError) process.BeginErrorReadLine();
            Exited = process.WaitForExitAsync();
        }

        public IOException StartupFailure()
        {
            var message = $"{_role} worker (PID {Process.Id}) exited during startup with code {Process.ExitCode}.";
            var error = Volatile.Read(ref _firstError);
            return new IOException(error is null ? message : $"{message} {error}");
        }
    }

    internal static async Task<int> RunRendererAsync(string[] args)
    {
        string Option(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.Ordinal))?
            .Substring(name.Length + 3) ?? throw new ArgumentException($"Missing --{name}.");
        var dataRoot = Option("dataRoot");
        CLIProgram.StartLog($"managed_render_server_{Environment.ProcessId}", dataRoot);
        var root = Option("projectRoot");
        var cacheRoot = Option("projectCacheDirectory");
        var pipeName = Option("guiPipe");
        var token = GetPrivateToken("PJFC_MANAGED_GUI_TOKEN");
        var editingToken = GetPrivateToken("PJFC_MANAGED_RENDER_TOKEN");
        var reader = new EditingPipeEndpoint(Option("renderPipe"), editingToken);
        CLIProgram.InitializeRenderRuntime(dataRoot, CLIProgram.GetOption(args, "ffmpegRoot", required: false) ?? "", requireFFmpeg: true);
#if WINDOWS || LINUX || (HEADLESS && !ANDROID_WORKER)
        AcceleratorsManager.IsRendering = false;
#endif
        await using var state = new EditingStateClient(EditingClient.Connect(reader, "managed-render-state"));
        await using var backend = new RenderBackendService(editing: state);
        backend.ExternalSourceAuthorizer = ProjectExternalSourceSystemAuthorization.AuthorizeAsync;
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await backend.VerifyEditingProjectAsync(root, startup.Token).ConfigureAwait(false);
        var allowedExternalSources = Option("allowExternalSources");
        await new NamedPipeRpcServer(new RenderWorkerDispatcher(backend, root, allowedExternalSources, cacheRoot), (ex, message) => Logger.Log(ex, message))
            .ListenAsync(pipeName, token, Option("parentPid"), stopOnDisconnect: true).ConfigureAwait(false);
        return 0;
    }

    private static string GetPrivateToken(string key)
    {
        var token = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, null);
        return token ?? throw new ArgumentException("A private worker token is required.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        Task? watch;
        lock (_gate) watch = _watchTask;
        _lifetime.Cancel();
        lock (_gate) _ready.TrySetCanceled(_lifetime.Token);
        if (watch is not null)
        {
            try { await watch.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Log(ex, "Stop managed project worker watcher"); }
        }
        await StopCurrentAsync(closeProject: true).ConfigureAwait(false);
        if (_uploadDirectory is { } path && Directory.Exists(path))
        {
            try
            {
                if (new DirectoryInfo(path).LinkTarget is null && new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is null)
                    Directory.Delete(path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean stopped project worker uploads"); }
        }
        _exited.TrySetResult();
        _lifetime.Dispose();
    }

    private async Task StopCurrentAsync(bool closeProject)
    {
        EditingClient? editingClient;
        NamedPipeRenderClientTransport? renderTransport;
        WorkerProcess? editingProcess, renderProcess;
        lock (_gate)
        {
            editingClient = _editingClient;
            _editingClient = null;
            renderTransport = _renderTransport;
            _renderTransport = null;
            editingProcess = _editingProcess;
            _editingProcess = null;
            renderProcess = _renderProcess;
            _renderProcess = null;
        }
        if (renderTransport is not null)
        {
            try { await renderTransport.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Dispose managed render transport"); }
        }
        try { await StopAsync(renderProcess?.Process).ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log(ex, "Stop managed render worker"); }
        if (editingClient is not null)
        {
            if (closeProject)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await editingClient.CloseProjectAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Close editing project worker"); }
            }
            try { await editingClient.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Dispose managed editing transport"); }
        }
        try { await StopAsync(editingProcess?.Process).ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log(ex, "Stop managed editing worker"); }
    }

    private static async Task StopAsync(Process? process)
    {
        if (process is null) return;
        using (process)
        {
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class EditingDispatcher(projectFrameCutServer owner) : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            => (EditingOperation)request.OperationCode is EditingOperation.OpenProject or EditingOperation.CloseProject
                ? ValueTask.FromResult(Error(request, RenderErrorCode.Unsupported, "Use project management to open and close the project."))
                : owner.SendEditingAsync(request, cancellationToken);
    }

    private sealed class ChildEditingDispatcher(EditingClient client) : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            => (EditingOperation)request.OperationCode is EditingOperation.OpenProject or EditingOperation.CloseProject
                ? ValueTask.FromResult(Error(request, RenderErrorCode.Unsupported, "Use project management to open and close the project."))
                : client.DispatchAsync(request, cancellationToken);
    }

    private sealed class RenderDispatcher(projectFrameCutServer owner) : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            => owner.SendRenderingAsync(request, cancellationToken);
    }

    private sealed class RenderWorkerDispatcher : IRpcDispatcher
    {
        private readonly RenderBackendService _backend;
        private readonly string _root;
        private readonly string _cacheRoot;
        private readonly bool _allowAllExternalSources;
        private readonly List<ProjectExternalSourceApproval> _fixedApprovals;
        private List<ProjectExternalSourceApproval> _activeApprovals;
        private readonly SemaphoreSlim _projectGate = new(1, 1);

        public RenderWorkerDispatcher(RenderBackendService backend, string root, string allowExternalSources, string cacheRoot)
        {
            _backend = backend;
            _root = root;
            _cacheRoot = cacheRoot;
            _allowAllExternalSources = string.Equals(allowExternalSources, "all", StringComparison.OrdinalIgnoreCase);
            _fixedApprovals = _allowAllExternalSources ? [] : ProjectExternalSourceDatabase.ParseApprovals(root, allowExternalSources);
            _activeApprovals = [];
        }

        private static List<ProjectExternalSourceApproval> CurrentProjectApprovals(string root) =>
            ProjectExternalSourceDatabase.Read(root).Assets.Select(static asset => new ProjectExternalSourceApproval
            {
                ImportId = asset.ImportId,
                ManifestSha256 = asset.ManifestSha256,
            }).ToList();

        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            bool changesProject = request.Operation is RenderOperation.OpenProject or RenderOperation.SetProjectExternalSources;
            if (changesProject) await _projectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (request.OperationCode == (int)ProjectManagementOperation.ReadArtifactChunk)
                {
                    var args = RenderRpcSerializer.Deserialize<ProjectArtifactChunkRequest>(request.Payload);
                    var part = _backend.ReadArtifactChunk(args.Artifact, args.Offset, args.Count);
                    return Reply(request, new ProjectArtifactChunk
                    { Length = part.Length, Content = part.Content, ContentType = IntegratedApiServer.ArtifactContentType(part.Path) });
                }
                switch (request.Operation)
                {
                    case RenderOperation.OpenProject:
                        var open = RenderRpcSerializer.Deserialize<OpenProjectRequest>(request.Payload);
                        open.ProjectRoot = _root;
                        open.UseSuppliedState = false;
                        open.CacheRoot = _cacheRoot;
                        open.ProxyRoot = open.CacheNamespace = "";
                        open.AllowedExternalSources = [.. _activeApprovals];
                        request.Payload = RenderRpcSerializer.Serialize(open);
                        break;
                    case RenderOperation.ListProjectExternalSources:
                        request.Payload = RenderRpcSerializer.Serialize(new ProjectExternalSourceCatalogRequest { ProjectRoot = _root });
                        break;
                    case RenderOperation.SetProjectExternalSources:
                        var selection = RenderRpcSerializer.Deserialize<SetProjectExternalSourcesRequest>(request.Payload);
                        var allowed = _allowAllExternalSources ? CurrentProjectApprovals(_root) : _fixedApprovals;
                        if (selection.AllowedSources.Any(source => !allowed.Any(allowed => allowed.ImportId == source.ImportId
                                && string.Equals(allowed.ManifestSha256, source.ManifestSha256, StringComparison.OrdinalIgnoreCase))))
                            return Error(request, RenderErrorCode.Unauthorized, "The server has not approved this external source.");
                        selection.ProjectRoot = _root;
                        request.Payload = RenderRpcSerializer.Serialize(selection);
                        var selected = await _backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                        if (selected.Error is null) _activeApprovals = selection.AllowedSources;
                        return selected;
                    case RenderOperation.StartDynamicPreview:
                        var preview = RenderRpcSerializer.Deserialize<StartDynamicPreviewRequest>(request.Payload);
                        preview.PreviewPipeName = preview.PreviewPipeToken = "";
                        request.Payload = RenderRpcSerializer.Serialize(preview);
                        break;
                    case RenderOperation.RenderProject:
                        var render = RenderRpcSerializer.Deserialize<RenderProjectRequest>(request.Payload);
                        render.ProjectRoot = _root;
                        render.OutputPath = "";
                        render.Background = false;
                        render.OutputFileName = Path.GetFileName(render.OutputFileName);
                        request.Payload = RenderRpcSerializer.Serialize(render);
                        break;
                    case RenderOperation.GetCapabilities or RenderOperation.CloseProject or RenderOperation.GetProjectSnapshot
                        or RenderOperation.GetTimeline or RenderOperation.GetAssetMetadata or RenderOperation.GetAvailableEffects
                        or RenderOperation.GetContentCatalog or RenderOperation.RenderTimelineFrame or RenderOperation.RenderTimelineSegment
                        or RenderOperation.RenderClipPreview or RenderOperation.RenderClipPreviewBatch or RenderOperation.RenderAudioSegment
                        or RenderOperation.GetJobStatus or RenderOperation.CancelJob or RenderOperation.ListRenderJobs or RenderOperation.ReleaseArtifact
                        or RenderOperation.StopDynamicPreview or RenderOperation.GenerateTimelineThumbnails or RenderOperation.RenderEffectBindingPreview
                        or RenderOperation.RenderEffectTryout
                        or RenderOperation.ListExternalVideoSourceClients or RenderOperation.ManageExternalVideoSourceClient
                        or RenderOperation.ControlPreviewAudio or RenderOperation.GetPreviewAudioClock:
                        break;
                    default:
                        return Error(request, RenderErrorCode.Unsupported, "This operation is unavailable in project sessions.");
                }
                return await _backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex) { return Error(request, RenderErrorCode.ArtifactNotFound, ex.Message); }
            catch (KeyNotFoundException ex) { return Error(request, RenderErrorCode.SessionNotFound, ex.Message); }
            catch (Exception ex) { return Failure(request, ex); }
            finally { if (changesProject) _projectGate.Release(); }
        }
    }
}
