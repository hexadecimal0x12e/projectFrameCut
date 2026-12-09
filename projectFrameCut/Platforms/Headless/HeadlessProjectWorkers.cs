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

internal sealed class HeadlessProjectWorkers : IManagedProjectWorkers
{
    private WorkerProcess? _editingProcess;
    private WorkerProcess? _renderProcess;
    private EditingClient? _editingClient;
    private NamedPipeRenderClientTransport? _renderTransport;
    private string? _uploadDirectory;
    private static bool _redirectWorkerLog;

    public IRpcDispatcher Editing { get; private set; } = null!;
    public IRpcDispatcher? Rendering { get; private set; }
    public Task Exited { get; private set; } = Task.CompletedTask;

    internal static async Task<int> RunManagerAsync(Uri listen, string token, string userDataRoot, string appDataRoot,
        string? allowed, string? ffmpegRoot, int timeoutSeconds, bool redirectWorkerLog, CancellationToken ct)
    {
        _redirectWorkerLog = redirectWorkerLog;
        var manifestPath = Path.Combine(userDataRoot, ProjectServerManifest.FileName);
        ProjectServerManifest manifest;
        try
        {
            await using var file = File.OpenRead(manifestPath);
            manifest = await ProjectServerManifest.ReadAsync(file, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException)
        {
            throw new InvalidDataException($"Cannot load server configuration '{manifestPath}'. {ex.Message}", ex);
        }

        var projectsRoot = Path.Combine(userDataRoot, "My Drafts");
        var endpoint = listen.AbsoluteUri.TrimEnd('/');
        CLIProgram.WriteServerStatus($"[Headless] Starting {manifest.DisplayName} ({manifest.ServerId:D}) at {endpoint}");
        CLIProgram.WriteServerStatus($"[Headless] User data directory: {userDataRoot}");
        CLIProgram.WriteServerStatus($"[Headless] Project directory: {projectsRoot}");
        CLIProgram.WriteServerStatus($"[Headless] Application data directory: {appDataRoot}");
        CLIProgram.WriteServerStatus($"[Headless] Shared cache directory: {MauiProgram.CachePath}");
        await using var sessions = new ManagedProjectSessions(projectsRoot, timeoutSeconds,
            (root, startRenderer, cancellation) => StartAsync(root, startRenderer, userDataRoot, appDataRoot, allowed, ffmpegRoot, cancellation),
            CLIProgram.WriteServerStatus);
        await using var server = new IntegratedApiServer();
        await server.StartAsync(new()
        {
            ListenUri = listen, RpcToken = token, ProjectSessions = sessions, ServerManifest = manifest,
            UserDataRoot = userDataRoot, DataRoot = appDataRoot,
            EditingRuntime = new EditingEffectRuntime(() => CLIProgram.InitializeRenderRuntime(appDataRoot, ffmpegRoot ?? "")),
            WarningSink = warning => Console.Error.WriteLine($"Warning: {warning}")
        }, ct).ConfigureAwait(false);
        CLIProgram.WriteServerStatus($"[Headless] Ready. Project management RPC: {endpoint}/projects/rpc");
        CLIProgram.WriteServerStatus($"[Headless] Server manifest: {endpoint}/server");
        CLIProgram.WriteServerStatus($"[Headless] Health check: {endpoint}/health. Idle session timeout: {timeoutSeconds}s. Press Ctrl+C to stop.");
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            CLIProgram.WriteServerStatus("[Headless] Stopping RPC server and closing project sessions...");
            await server.StopAsync().ConfigureAwait(false);
            CLIProgram.WriteServerStatus("[Headless] RPC server stopped.");
        }
    }

    private static async Task<IManagedProjectWorkers> StartAsync(string root, bool startRenderer, string userDataRoot, string appDataRoot,
        string? allowed, string? ffmpegRoot, CancellationToken ct)
    {
        var workers = new HeadlessProjectWorkers();
        string id = Guid.NewGuid().ToString("N");
        var gui = Endpoint("edit");
        var reader = Endpoint("state");
        var renderer = Endpoint("render");
        try
        {
            string projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var editingProcess = workers._editingProcess = StartProcess("editing_server", "Editing", projectName, gui, reader, ffmpegRoot,
                $"--projectRoot={root}", $"--dataRoot={appDataRoot}", $"--userDataRoot={userDataRoot}", "--readOnlyRenderPipe");
            var transport = new NamedPipeRenderClientTransport(gui.PipeName, gui.Token, "managed-editing");
            workers._editingClient = new(transport, "managed-editing");
            var opened = await AwaitReadyAsync(() => workers._editingClient.OpenProjectAsync(new() { ProjectRoot = root }, ct),
                editingProcess, ct).ConfigureAwait(false);
            if (opened.NeedsRecoveryChoice)
                throw new InvalidOperationException("This project requires recovery before it can be opened remotely.");
            workers._uploadDirectory = Path.Combine(opened.State.ProjectRoot, ".projectFrameCut-uploads",
                opened.State.Version.SessionId.ToString("N"));
            workers.Editing = new EditingDispatcher(transport);
            workers.Exited = editingProcess.Exited;
            if (!startRenderer) return workers;

            var renderProcess = workers._renderProcess = StartProcess("managed_render_server", "Rendering", projectName, renderer, reader, ffmpegRoot,
                $"--projectRoot={opened.State.ProjectRoot}", $"--dataRoot={appDataRoot}", $"--userDataRoot={userDataRoot}",
                $"--allowExternalSources={allowed}");
            CLIProgram.WriteServerStatus($"[Headless] Started Rendering worker (PID {renderProcess.Process.Id}) for '{root}'. Waiting for RPC readiness.");
            workers.Exited = Task.WhenAny(editingProcess.Exited, renderProcess.Exited);
            workers._renderTransport = new(renderer.PipeName, renderer.Token, "managed-render");
            var ready = await AwaitReadyAsync(() => workers._renderTransport.SendAsync(new()
            {
                RequestId = Guid.NewGuid(), ClientId = "managed-render", Operation = RenderOperation.GetCapabilities
            }, ct), renderProcess, ct, editingProcess).ConfigureAwait(false);
            ProjectManagementClient.ThrowIfError(ready);
            workers.Rendering = new RenderDispatcher(workers._renderTransport);
            return workers;
        }
        catch
        {
            try { await workers.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Clean project workers after startup failure"); }
            throw;
        }

        EditingPipeEndpoint Endpoint(string name) => new($"pjfc-{name}-{id}", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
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

    private static WorkerProcess StartProcess(string command, string role, string projectName, EditingPipeEndpoint primary, EditingPipeEndpoint reader,
        string? ffmpegRoot, params string[] args)
    {
        var executable = CliProcessLauncher.GetExecutableCandidates().FirstOrDefault()
            ?? throw new InvalidOperationException("Cannot locate the headless executable.");
        var info = CliProcessLauncher.CreateStartInfo(executable, noConsole: true);
        info.ArgumentList.Add(command);
        info.ArgumentList.Add($"--guiPipe={primary.PipeName}");
        info.ArgumentList.Add($"--renderPipe={reader.PipeName}");
        info.ArgumentList.Add($"--parentPid={Environment.ProcessId}");
        if (_redirectWorkerLog)
        {
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.ArgumentList.Add($"--consoleLog");
        }
        if (MyLoggerExtensions.LoggingDiagnosticInfo) info.ArgumentList.Add($"--logDiagnostic");
        info.Environment["PJFC_MANAGED_GUI_TOKEN"] = primary.Token;
        info.Environment["PJFC_MANAGED_RENDER_TOKEN"] = reader.Token;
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
                if (_redirectWorkerLog) Console.Error.WriteLine($"[{_projectName} {_role}] {e.Data}");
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
        var pipeName = Option("guiPipe");
        var token = GetPrivateToken("PJFC_MANAGED_GUI_TOKEN");
        var editingToken = GetPrivateToken("PJFC_MANAGED_RENDER_TOKEN");
        var reader = new EditingPipeEndpoint(Option("renderPipe"), editingToken);
        CLIProgram.InitializeRenderRuntime(dataRoot, CLIProgram.GetOption(args, "ffmpegRoot", required: false) ?? "", requireFFmpeg: true);
        AcceleratorsManager.IsRendering = false;
        await using var state = new EditingStateClient(EditingClient.Connect(reader, "managed-render-state"));
        await using var backend = new RenderBackendService(editing: state);
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await backend.VerifyEditingProjectAsync(root, startup.Token).ConfigureAwait(false);
        var approvals = ProjectExternalSourceDatabase.ParseApprovals(root, Option("allowExternalSources"));
        await new NamedPipeRpcServer(new RenderWorkerDispatcher(backend, root, approvals), (ex, message) => Logger.Log(ex, message))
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
        try
        {
            try { if (_renderTransport is not null) await _renderTransport.DisposeAsync().ConfigureAwait(false); }
            finally { await StopAsync(_renderProcess?.Process).ConfigureAwait(false); }
        }
        finally
        {
            try
            {
                if (_editingClient is not null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await _editingClient.CloseProjectAsync(timeout.Token).ConfigureAwait(false); }
                    catch (Exception ex) { Logger.Log(ex, "Close editing project worker"); }
                    await _editingClient.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await StopAsync(_editingProcess?.Process).ConfigureAwait(false);
                if (_uploadDirectory is { } path && Directory.Exists(path))
                {
                    try
                    {
                        if (new DirectoryInfo(path).LinkTarget is null && new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is null)
                            Directory.Delete(path, true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean stopped project worker uploads"); }
                }
            }
        }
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

    private sealed class EditingDispatcher(IRenderTransport transport) : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            => (EditingOperation)request.OperationCode is EditingOperation.OpenProject or EditingOperation.CloseProject
                ? ValueTask.FromResult(Error(request, RenderErrorCode.Unsupported, "Use project management to open and close the project."))
                : transport.SendAsync(request, cancellationToken);
    }

    private sealed class RenderDispatcher(IRenderTransport transport) : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            => transport.SendAsync(request, cancellationToken);
    }

    private sealed class RenderWorkerDispatcher(RenderBackendService backend, string root,
        IReadOnlyList<ProjectExternalSourceApproval> approvals) : IRpcDispatcher
    {
        private List<ProjectExternalSourceApproval> _activeApprovals = [.. approvals];
        private readonly SemaphoreSlim _projectGate = new(1, 1);

        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            bool changesProject = request.Operation is RenderOperation.OpenProject or RenderOperation.SetProjectExternalSources;
            if (changesProject) await _projectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (request.OperationCode == (int)ProjectManagementOperation.ReadArtifactChunk)
                {
                    var args = RenderRpcSerializer.Deserialize<ProjectArtifactChunkRequest>(request.Payload);
                    var part = backend.ReadArtifactChunk(args.Artifact, args.Offset, args.Count);
                    return Reply(request, new ProjectArtifactChunk
                    { Length = part.Length, Content = part.Content, ContentType = IntegratedApiServer.ArtifactContentType(part.Path) });
                }
                switch (request.Operation)
                {
                    case RenderOperation.OpenProject:
                        var open = RenderRpcSerializer.Deserialize<OpenProjectRequest>(request.Payload);
                        open.ProjectRoot = root;
                        open.UseSuppliedState = false;
                        open.CacheRoot = open.ProxyRoot = open.CacheNamespace = "";
                        open.AllowedExternalSources = [.. _activeApprovals];
                        request.Payload = RenderRpcSerializer.Serialize(open);
                        break;
                    case RenderOperation.ListProjectExternalSources:
                        request.Payload = RenderRpcSerializer.Serialize(new ProjectExternalSourceCatalogRequest { ProjectRoot = root });
                        break;
                    case RenderOperation.SetProjectExternalSources:
                        var selection = RenderRpcSerializer.Deserialize<SetProjectExternalSourcesRequest>(request.Payload);
                        if (selection.AllowedSources.Any(source => !approvals.Any(allowed => allowed.ImportId == source.ImportId
                                && string.Equals(allowed.ManifestSha256, source.ManifestSha256, StringComparison.OrdinalIgnoreCase))))
                            return Error(request, RenderErrorCode.Unauthorized, "The server has not approved this external source.");
                        selection.ProjectRoot = root;
                        request.Payload = RenderRpcSerializer.Serialize(selection);
                        var selected = await backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                        if (selected.Error is null) _activeApprovals = selection.AllowedSources;
                        return selected;
                    case RenderOperation.StartDynamicPreview:
                        var preview = RenderRpcSerializer.Deserialize<StartDynamicPreviewRequest>(request.Payload);
                        preview.PreviewPipeName = preview.PreviewPipeToken = "";
                        request.Payload = RenderRpcSerializer.Serialize(preview);
                        break;
                    case RenderOperation.RenderProject:
                        var render = RenderRpcSerializer.Deserialize<RenderProjectRequest>(request.Payload);
                        render.ProjectRoot = root;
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
                        or RenderOperation.ListExternalVideoSourceClients or RenderOperation.ManageExternalVideoSourceClient
                        or RenderOperation.ControlPreviewAudio or RenderOperation.GetPreviewAudioClock:
                        break;
                    default:
                        return Error(request, RenderErrorCode.Unsupported, "This operation is unavailable in project sessions.");
                }
                return await backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex) { return Error(request, RenderErrorCode.ArtifactNotFound, ex.Message); }
            catch (KeyNotFoundException ex) { return Error(request, RenderErrorCode.SessionNotFound, ex.Message); }
            catch (Exception ex) { return Failure(request, ex); }
            finally { if (changesProject) _projectGate.Release(); }
        }
    }
}
