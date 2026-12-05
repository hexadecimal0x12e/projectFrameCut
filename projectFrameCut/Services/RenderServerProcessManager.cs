using projectFrameCut.Editing;
using projectFrameCut.Rpc;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FFmpeg.AutoGen;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
#if WINDOWS || LINUX || HEADLESS
using projectFrameCut.Render.HwAccelEngine;
#endif
#if ANDROID
using projectFrameCut.Platforms.Android;
using projectFrameCut.Render.PluginIsolation;
#endif

namespace projectFrameCut.Services;

internal sealed class RenderServerProcessManager : IAsyncDisposable
{
    private const int DefaultHttpRpcPort = 39485;
    private static readonly TimeSpan WorkerShutdownTimeout = TimeSpan.FromSeconds(30);

    private readonly string _clientId;
    private string _pipeName = $"projectFrameCut-render-{Guid.NewGuid():N}";
    private string _token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
    private string? _projectRoot;
    private bool _independentWorker;
    private string _projectName = "UnnamedProject";
    private Process? _process;
    private Task? _workerExitTask;
    private IRenderTransport? _transport;
    private IRenderClient? _client;
    private RenderServiceHost? _directHost;
    private CancellationTokenSource? _editingRelayLifetime;
    private Task? _editingRelay;
    private Guid? _jobId;
#if ANDROID
    private AndroidRenderWorkerController? _androidWorker;
    private AndroidProjectWorker? _androidProcess;
    private AndroidPreviewAudioPlayer? _androidPreviewAudio;
    internal bool IsShellExport => _androidProcess is not null && _jobId.HasValue;
    internal Task? ShellExportExit => _workerExitTask;
#endif

    public RenderServerProcessManager(string clientId)
    {
        _clientId = string.IsNullOrWhiteSpace(clientId) ? $"client-{Guid.NewGuid():N}" : clientId;
    }

    public IRenderClient Client => _client ?? throw new InvalidOperationException("Render RPC server has not been started.");

    /// <summary>
    /// The project directory this backend was started for, or null when started
    /// without one. Used to keep each project bound to its own backend process.
    /// </summary>
    public string? ProjectRoot => _projectRoot;
    public bool IsIndependentWorker => _independentWorker;
    public bool UsesEditing { get; private set; }
    public Guid? JobId => _jobId;
    public string? CliPreviewPath { get; private set; }
    public Task? WorkerExitTask
    {
        get
        {
            if (_independentWorker) return null;
            return _workerExitTask;
        }
    }

    /// <summary>
    /// Requests a CLI render worker to stop and gives it a bounded grace period
    /// to release encoders, GPU resources and temporary files. The owner process
    /// remains responsible for the final cleanup when the worker is stuck.
    /// </summary>
    public async Task CancelCliRenderAsync(Guid jobId)
    {
        if (_client is null || _jobId != jobId) return;
        var deadline = DateTime.UtcNow + WorkerShutdownTimeout;

        try
        {
            await _client.CancelJobAsync(jobId).AsTask().WaitAsync(RemainingShutdownTime(deadline, TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
        catch { }

#if ANDROID
        if (_androidProcess is not null)
        {
            try { await _client.CloseProjectAsync(Guid.Empty).AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { }
            if (_workerExitTask is not null)
            {
                try { await _workerExitTask.WaitAsync(RemainingShutdownTime(deadline, TimeSpan.Zero)).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
            await _androidProcess.DisposeAsync().ConfigureAwait(false);
            _androidProcess = null;
        }
#endif
        if (_process is null) return;

        try
        {
            // Closing the RPC session tells the worker to stop its server loop
            // once the render pipeline has observed cancellation.
            await _client.CloseProjectAsync(Guid.Empty).AsTask().WaitAsync(RemainingShutdownTime(deadline, TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
        catch { }

        await WaitForWorkerExitOrKillAsync(_process, RemainingShutdownTime(deadline, TimeSpan.Zero)).ConfigureAwait(false);
    }

    public static bool SupportsCliRenderProcess
    {
        get
        {
#if ANDROID
            return AndroidProjectWorker.Mode != AndroidProjectWorkerMode.InProcess;
#elif WINDOWS || LINUX || MACOS || HEADLESS
            return !SettingsManager.IsBoolSettingTrue("render_ForceDirectRenderTransport");
#else
            return false;
#endif
        }
    }

    /// <param name="projectRoot">
    /// Project directory to hand to the server process. The optional HTTP RPC
    /// server preloads it so clients do not hit a "server has no project" error.
    /// </param>
    /// <param name="projectName">
    /// The name of the project. This is used to identify the project in the UI.
    /// </param>
    public void Start(string? projectRoot = null, bool independentWorker = false, string? projectName = null, CancellationToken cancellationToken = default,
        bool useEditing = false, IRpcDispatcher? editingRelay = null)
    {
        if (_client is not null) return;
        cancellationToken.ThrowIfCancellationRequested();
        _projectRoot = string.IsNullOrWhiteSpace(projectRoot) ? null : Path.GetFullPath(projectRoot);
        _independentWorker = independentWorker;
        UsesEditing = useEditing;
        var editing = useEditing
            ? EditingRpcBootstrap.ForProject(_projectRoot) ?? throw new InvalidOperationException("No Editing RPC session is open for this render worker's project.")
            : null;
        var editingEndpoint = editing?.RenderEndpoint;
        _projectName = string.IsNullOrWhiteSpace(projectName) ? Localized._Unknown : projectName;

        if (!SupportsCliRenderProcess)
        {
            var client = editingRelay is null ? editing?.CreateRenderClient() : new EditingClient(new DirectRenderTransport(editingRelay), _clientId);
            _directHost = new RenderServiceHost(_clientId, previewAudioSinkFactory: PreviewAudioSinkFactory.Instance,
                editing: client is null ? null : new EditingStateClient(client));
            _client = _directHost.Client;
            return;
        }

        if (editingRelay is not null)
        {
            _editingRelayLifetime = new();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
#if ANDROID
            var relay = new UnixSocketRenderServer(editingRelay);
            if (AndroidProjectWorker.Mode == AndroidProjectWorkerMode.MultiProcess)
            {
                int port = 0;
                _editingRelay = relay.RunLoopbackAsync(token, value => port = value, _editingRelayLifetime.Token);
                editingEndpoint = new(string.Empty, token) { LoopbackPort = port };
            }
            else
            {
                editingEndpoint = new(AndroidRenderWorkerController.CreateSocketPath(), token, UnixSocket: true);
                _editingRelay = relay.RunAsync(editingEndpoint.PipeName, token, _editingRelayLifetime.Token);
            }
#else
            editingEndpoint = new($"projectFrameCut-remote-state-{Guid.NewGuid():N}", token);
            _editingRelay = new NamedPipeRpcServer(editingRelay, (ex, message) => Log(ex, message))
                .ListenAsync(editingEndpoint.PipeName, token, cancellationToken: _editingRelayLifetime.Token);
#endif
            if (_editingRelay.IsCompleted) _editingRelay.GetAwaiter().GetResult();
        }

#if ANDROID
        if (AndroidProjectWorker.Mode == AndroidProjectWorkerMode.MultiProcess)
            StartAndroidShellWorker(AndroidWorkerRole.Rendering, cancellationToken, editingEndpoint, privateRender: editingRelay is not null);
        else
            StartAndroidEditorWorker(cancellationToken, editingEndpoint, privateRender: editingRelay is not null);
#else
        if (_independentWorker && TryConnectRegisteredWorker()) return;
        var enableHttp = editingRelay is null && SettingsManager.IsBoolSettingTrue("render_RpcServerEnableHttp");
#if WINDOWS || MACOS || LINUX || HEADLESS
        List<Exception> failures = [];
        foreach (var executable in CliProcessLauncher.GetExecutableCandidates("render"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                StartProcess(executable, enableHttp);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }
        if (failures.Any(ex => ex is RenderWorkerExitedException))
            throw new RenderWorkerExitedException("The render RPC backend exited during startup.", new AggregateException(failures));
#if WINDOWS
        throw new InvalidOperationException("Unable to start RPC server. Please ensure that the longer App alias is enabled in the Settings->Apps->Advanced->App execution alias.", new AggregateException(failures));
#else
        throw new InvalidOperationException("Unable to start RPC server. Please ensure that the application CLI executable is available.", new AggregateException(failures));
#endif
#else
        throw new PlatformNotSupportedException("The projectFrameCut Render RPC server is not supported on this platform. Use In-Process RPC Backend mode.");
#endif

        [UnsupportedOSPlatform("ios")]
        void StartProcess(string execPath, bool withHttp)
        {
            if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()) throw new InvalidOperationException("RPC Worker process was not available on mobile.");
            var noConsole = !SettingsManager.IsBoolSettingTrue("render_RpcServerShowConsole");
            var startInfo = CliProcessLauncher.CreateStartInfo(execPath, noConsole);
            startInfo.ArgumentList.Add("rpc_server");
            startInfo.ArgumentList.Add($"--pipe={_pipeName}");
            startInfo.ArgumentList.Add($"--token={_token}");
            if (editingRelay is not null) startInfo.ArgumentList.Add("--privateRender");
            if (editingEndpoint is not null)
            {
                startInfo.ArgumentList.Add($"--editingPipe={editingEndpoint.PipeName}");
                startInfo.ArgumentList.Add($"--editingToken={editingEndpoint.Token}");
            }
            if (!_independentWorker)
            {
                startInfo.ArgumentList.Add($"--parentPid={Environment.ProcessId}");
            }
            startInfo.ArgumentList.Add($"--dataRoot={MauiProgram.BasicDataPath}");
            if (_projectRoot is not null)
            {
                startInfo.ArgumentList.Add($"--projectRoot={_projectRoot}");
            }
            startInfo.ArgumentList.Add($"--ffmpegRoot={ffmpeg.RootPath}");
#if WINDOWS || LINUX || HEADLESS
            startInfo.ArgumentList.Add($"--previewAcceleratorDeviceName={AcceleratorsManager.GetConfiguration().MainAcceleratorName}");
#endif
            startInfo.ArgumentList.Add($"--locale={Localized._LocaleId_}");
            startInfo.ArgumentList.Add($"--preferHwAccelDecoder={SettingsManager.IsBoolSettingTrueOrDefault("codec_PreferredHWAccelDecoding", true)}");
            startInfo.ArgumentList.Add($"--preferHwAccelEncoder={SettingsManager.IsBoolSettingTrueOrDefault("codec_PreferredHWAccelEncoding", true)}");
            if (withHttp)
            {
                var portSetting = SettingsManager.GetSetting("render_RpcServerHttpPort", "");
                var port = int.TryParse(portSetting, out var parsedPort) && parsedPort > 0 && parsedPort < 65536
                    ? parsedPort
                    : DefaultHttpRpcPort;
                var httpToken = Convert.ToHexString(Guid.NewGuid().ToByteArray());
                startInfo.ArgumentList.Add($"--http=http://127.0.0.1:{port}");
                startInfo.ArgumentList.Add($"--httpToken={httpToken}");
                Log($"Starting RPC server with HTTP endpoint on port {port} (token: {httpToken})");
            }

            if (Environment.GetCommandLineArgs().Contains("--disablePlugins")) startInfo.ArgumentList.Add("--disablePlugins");
            startInfo.ArgumentList.Add("--consoleLog");
            if (MyLoggerExtensions.LoggingDiagnosticInfo)
            {
                startInfo.ArgumentList.Add("--logDiagnostic");
            }
            startInfo.EnvironmentVariables["DOTNET_gcServer"] = "1";
            startInfo.EnvironmentVariables["DOTNET_GCHeapCount"] = Environment.ProcessorCount.ToString("x");
            ApplyAdditionalBackendOptions(startInfo);
            try
            {
                var loggedArgs = startInfo.ArgumentList.Select(arg => arg.StartsWith("--editingToken=", StringComparison.OrdinalIgnoreCase)
                    ? "--editingToken=<redacted>"
                    : editingRelay is not null && arg.StartsWith("--token=", StringComparison.OrdinalIgnoreCase) ? "--token=<redacted>" : arg);
                LogDiagnostic($"Starting worker {startInfo.FileName} with args: {JsonSerializer.Serialize(loggedArgs)}");
                _process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Unable to start pjfc-cli.exe RPC server.");
                ProcessPriorityBoost.RaiseToHighest(_process);
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _process.Exited += (_, _) => exited.TrySetResult();
                _process.EnableRaisingEvents = true;
                _workerExitTask = exited.Task;
                if (noConsole)
                {
                    _process.ErrorDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                            Log(e.Data, "RPCWorker Stderr");
                    };
                    _process.OutputDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                            Log(e.Data, "RPCWorker Stdout");
                    };
                    _process.BeginErrorReadLine();
                    _process.BeginOutputReadLine();

                }

                var transport = new NamedPipeRenderClientTransport(_pipeName, _token, _clientId, editingRelay is null ? GetPersistentAuthorizations() : []);
                var client = new RenderClient(transport, _clientId);
                _transport = transport;
                _client = client;
                WaitForServer(client, _process, cancellationToken);
                if (_independentWorker) SaveRegistration();
            }
            catch (Exception ex)
            {
                Log(ex, $"Start RPC worker '{execPath}'", this);
#if WINDOWS && DEBUG
                if (ex is TimeoutException)
                    CaptureThreadStacksBeforeRestart();
#endif
                try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { _process?.Kill(entireProcessTree: true); } catch { }
                _process?.Dispose();
                _process = null;
                _workerExitTask = null;
                _client = null;
                _transport = null;
                cancellationToken.ThrowIfCancellationRequested();
                if (withHttp)
                {
                    // A failing optional HTTP endpoint (for example the port is
                    // already taken) must not take down the named-pipe backend.
                    Debug.WriteLine($"[RenderRPC] Starting the RPC server with the HTTP endpoint failed ({ex.Message}); retrying without --http.");
                    StartProcess(execPath, false);
                    return;
                }
                throw;
            }
        }
#endif
    }

    public void StartCliRender(CliRenderProcessOptions options, CancellationToken cancellationToken = default)
    {
        if (_client is not null) return;
        if (!SupportsCliRenderProcess)
            throw new PlatformNotSupportedException("An external CLI render process is not available on this platform or has been disabled in settings.");

        _projectRoot = Path.GetFullPath(options.ProjectRoot);
        _independentWorker = true;
        _jobId = options.JobId == Guid.Empty ? Guid.NewGuid() : options.JobId;
        CliPreviewPath = options.PreviewPath;
#if ANDROID
        options = options with { JobId = _jobId.Value };
        if (AndroidProjectWorker.Mode == AndroidProjectWorkerMode.MultiProcess)
            StartAndroidShellWorker(AndroidWorkerRole.Export, cancellationToken,
                renderArguments: AndroidRenderCommand.Build(options, shell: true)[1..]);
        else
            StartAndroidRenderTask(options);
#else
        StartCliProcess(options with { JobId = _jobId.Value });
#endif
    }

    public bool TryReconnectCliRender(string? projectRoot)
    {
        if (_client is not null || !SupportsCliRenderProcess) return false;
#if ANDROID
        return TryReconnectAndroidRenderTask(projectRoot);
#else
        try
        {
            if (!File.Exists(RegistrationPath)) return false;
            var registration = System.Text.Json.JsonSerializer.Deserialize<WorkerRegistration>(File.ReadAllText(RegistrationPath));
            if (registration is null || !string.Equals(registration.Kind, "cli-render", StringComparison.Ordinal)) return false;
            if (registration.JobId == Guid.Empty || string.IsNullOrWhiteSpace(registration.ProjectRoot)) return false;
            if (projectRoot is not null && !SamePath(registration.ProjectRoot, projectRoot)) return false;
            using var process = Process.GetProcessById(registration.ProcessId);
            if (process.HasExited) return false;

            _projectRoot = Path.GetFullPath(registration.ProjectRoot);
            _independentWorker = true;
            _jobId = registration.JobId;
            CliPreviewPath = registration.PreviewPath;
            _pipeName = registration.PipeName;
            _token = registration.Token;
            var transport = new NamedPipeRenderClientTransport(_pipeName, _token, _clientId, GetPersistentAuthorizations());
            var client = new RenderClient(transport, _clientId);
            _transport = transport;
            _client = client;
            WaitForServer(client, null);
            return true;
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _client = null;
            _transport = null;
            _jobId = null;
            return false;
        }
#endif
    }

#if ANDROID
    private void StartAndroidShellWorker(AndroidWorkerRole role, CancellationToken cancellationToken,
        EditingPipeEndpoint? editing = null, bool privateRender = false, string[]? renderArguments = null)
    {
        if (editing is not null && editing.LoopbackPort is null)
            throw new InvalidOperationException("Reopen the project after changing the Android worker mode.");
        try
        {
            _androidProcess = Task.Run(() => AndroidProjectWorker.StartAsync(role, _projectRoot, cancellationToken,
                editing?.LoopbackPort, editing?.Token, privateRender, renderArguments), cancellationToken).GetAwaiter().GetResult();
            var transport = new UnixSocketRenderClientTransport(_androidProcess.GuiPort, _androidProcess.Token, _clientId);
            _transport = transport;
            _client = new RenderClient(transport, _clientId);
            WaitForServer(_client, null, cancellationToken, _androidProcess.Exit);
            if (role == AndroidWorkerRole.Rendering)
            {
                try
                {
                    // Render publishes its audio port before the GUI RPC becomes available.
                    if (_androidProcess.TryReadPortAsync(AndroidPreviewAudioProtocol.PortName, cancellationToken).GetAwaiter().GetResult() is int audioPort)
                        _androidPreviewAudio = new(audioPort, _androidProcess.Token);
                    else Log("The Android Render worker did not publish a preview audio port.", "warning");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log(ex, "Read Android preview audio port");
                }
            }
            _workerExitTask = _androidProcess.Exit is { } exit ? Task.WhenAny(exit, transport.Disconnected) : transport.Disconnected;
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _androidProcess?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _androidProcess = null;
            _client = null;
            _transport = null;
            _jobId = null;
            throw;
        }
    }

    private void StartAndroidEditorWorker(CancellationToken cancellationToken, EditingPipeEndpoint? editingEndpoint, bool privateRender)
    {
        _pipeName = AndroidRenderWorkerController.CreateSocketPath();
        var dataRoot = MauiProgram.BasicDataPath;
        try
        {
            _androidWorker = AndroidRenderWorkerController.StartEditorWorker(
                _pipeName,
                _token,
                dataRoot,
                _projectRoot,
                _projectName,
                ffmpeg.RootPath, editingEndpoint, privateRender);
            ConnectAndroidTransport(cancellationToken, privateRender);
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            try { _androidWorker?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _androidWorker = null;
            _client = null;
            _transport = null;
            throw;
        }
    }

    private void StartAndroidRenderTask(CliRenderProcessOptions options)
    {
        _pipeName = AndroidRenderWorkerController.CreateSocketPath();
        var dataRoot = MauiProgram.BasicDataPath;
        try
        {
            _androidWorker = AndroidRenderWorkerController.StartRenderTask(
                _pipeName,
                _token,
                dataRoot,
                _projectName,
                options);
            ConnectAndroidTransport();
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _androidWorker = null;
            _client = null;
            _transport = null;
            _jobId = null;
            throw;
        }
    }

    private bool TryReconnectAndroidRenderTask(string? projectRoot)
    {
        try
        {
            if (!File.Exists(RegistrationPath)) return false;
            var registration = System.Text.Json.JsonSerializer.Deserialize<WorkerRegistration>(File.ReadAllText(RegistrationPath));
            if (registration is null || !string.Equals(registration.Kind, "android-render", StringComparison.Ordinal)) return false;
            if (registration.JobId == Guid.Empty || string.IsNullOrWhiteSpace(registration.ProjectRoot)) return false;
            if (string.IsNullOrWhiteSpace(registration.PipeName) || string.IsNullOrWhiteSpace(registration.Token)) return false;
            if (!File.Exists(registration.PipeName)) return false;
            if (projectRoot is not null && !SamePath(registration.ProjectRoot, projectRoot)) return false;

            _projectRoot = Path.GetFullPath(registration.ProjectRoot);
            _independentWorker = true;
            _jobId = registration.JobId;
            CliPreviewPath = registration.PreviewPath;
            _pipeName = registration.PipeName;
            _token = registration.Token;
            ConnectAndroidTransport();
            return true;
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _client = null;
            _transport = null;
            _jobId = null;
            return false;
        }
    }

    private void ConnectAndroidTransport(CancellationToken cancellationToken = default, bool privateRender = false)
    {
        var transport = new UnixSocketRenderClientTransport(_pipeName, _token, _clientId, privateRender ? [] : GetPersistentAuthorizations());
        var client = new RenderClient(transport, _clientId);
        _transport = transport;
        _client = client;
        WaitForServer(client, null, cancellationToken, _androidWorker?.Disconnected);
        _workerExitTask = _androidWorker is null ? transport.Disconnected
            : Task.WhenAny(_androidWorker.Disconnected, transport.Disconnected);
    }

#endif

    private void StartCliProcess(CliRenderProcessOptions options)
    {
        Exception? firstError = null;
        foreach (var executable in CliProcessLauncher.GetExecutableCandidates("render"))
        {
            try
            {
                var startInfo = CliProcessLauncher.CreateStartInfo(executable, true);
                startInfo.ArgumentList.Add("render");
                Add("project", options.ProjectRoot);
                Add("projectCacheDirectory", string.IsNullOrWhiteSpace(options.CacheRoot) ? ProjectCachePaths.Initialize(options.ProjectRoot, options.ProjectName) : options.CacheRoot);
                Add("externalSourceApprovals", Convert.ToBase64String(RenderRpcSerializer.Serialize(new SetProjectExternalSourcesRequest { AllowedSources = options.AllowedExternalSources })));
                Add("output", options.OutputPath);
                Add("output_options", $"{options.Width},{options.Height},{options.FrameRate},{options.PixelFormat},{options.Encoder}");
                if (options.FinalVideoBitRate is long bitRate) Add("finalVideoBitRate", bitRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add("target", options.WriteToVoid ? "void" : "all");
                Add("userDataRoot", options.UserDataRoot);
                Add("dataRoot", MauiProgram.BasicDataPath);
#if WINDOWS || LINUX || HEADLESS
                var accelerators = AcceleratorsManager.GetConfiguration();
                Add("acceleratorDeviceName", accelerators.MainAcceleratorName);
                Add("acceleratorDeviceNames", string.Join(",", accelerators.RenderingAcceleratorNames));
                Add("multiAccelerator", accelerators.EnableMultiAccel.ToString());
#endif
                Add("FFmpegLibraryPath", options.FFmpegLibraryPath);
                Add("maxParallelThreads", Math.Max(1, options.MaxParallelThreads).ToString());
                Add("allowWorkerOversubscription", options.AllowWorkerOversubscription.ToString());
                Add("renderAheadFrames", options.RenderAheadFrames.ToString());
                Add("enableMemoryBudget", options.EnableMemoryBudget.ToString());
                Add("maxBufferedBytes", options.MaxBufferedBytes.ToString());
                Add("enableGpuBufferPoolLimit", options.EnableGpuBufferPoolLimit.ToString());
                Add("gpuBufferPoolMaxBytes", options.GpuBufferPoolMaxBytes.ToString());
                Add("GCOptions", Math.Clamp(options.GcOption, 0, 2).ToString());
                Add("enableThreadAffinity", options.EnableThreadAffinity.ToString());
                Add("coreAffinityOverride", string.Join(",", options.WorkerCPUCoreIndexs));
                Add("reuseDynamicPreviewCache", options.ReuseDynamicPreviewCache.ToString());
                Add("incrementalRendering", options.EnableDeferredComposition.ToString());
                Add("preferHwAccelDecoder", options.UseHwAccelDecoder.ToString());
                Add("preferHwAccelEncoder", options.UseHwAccelEncoder.ToString());
                Add("chunkRender", options.ChunkRender.ToString());
                if (options.ChunkFrames is uint chunkFrames) Add("chunkFrames", chunkFrames.ToString());
                if (options.ChunkSeconds is double chunkSeconds) Add("chunkSeconds", chunkSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add("chunkResume", options.ChunkResume.ToString());
                Add("chunkKeepFiles", options.ChunkKeepFiles.ToString());
                Add("rpcPipe", _pipeName);
                Add("rpcToken", _token);
                Add("jobId", options.JobId.ToString("D"));
                Add("projectName", options.ProjectName);
                Add("background", options.Background.ToString());
                Add("temp_path", options.TempPath.ToString());
                if (!string.IsNullOrWhiteSpace(options.PreviewPath)) Add("preview_path", options.PreviewPath);
                startInfo.ArgumentList.Add("--consoleLog");
                if (MyLoggerExtensions.LoggingDiagnosticInfo) startInfo.ArgumentList.Add("--logDiagnostic");
                ApplyAdditionalBackendOptions(startInfo);
                Add("timelineSource", options.TimelineSource);

                _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start the CLI renderer.");
                ProcessPriorityBoost.RaiseToHighest(_process);
                AttachProcessLogging(_process);
                var transport = new NamedPipeRenderClientTransport(_pipeName, _token, _clientId, GetPersistentAuthorizations());
                var client = new RenderClient(transport, _clientId);
                _transport = transport;
                _client = client;
                WaitForServer(client, _process);
                SaveRegistration("cli-render", options);
                return;

                void Add(string name, string value) => startInfo.ArgumentList.Add($"--{name}={value}");
            }
            catch (Exception ex)
            {
                Log(ex, $"Start CLI render worker '{executable}'", this);
                firstError ??= ex;
                try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { _process?.Kill(entireProcessTree: true); } catch { }
                _process?.Dispose();
                _process = null;
                _client = null;
                _transport = null;
            }
        }
        throw new InvalidOperationException("Unable to start pjfc-cli in render mode.", firstError);
    }

    private static void ApplyAdditionalBackendOptions(ProcessStartInfo startInfo)
    {
        ApplyAdditionalBackendOption(startInfo, "render_RpcServerExtraArguments", SettingsManager.GetSetting("render_RpcServerExtraArguments"));
        ApplyAdditionalBackendOption(startInfo, "render_RpcServerEnvironmentVariables", SettingsManager.GetSetting("render_RpcServerEnvironmentVariables"));
    }

    internal static void ApplyAdditionalBackendOption(ProcessStartInfo startInfo, string id, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        switch (id)
        {
            case "render_RpcServerExtraArguments":
                var args = JsonSerializer.Deserialize<string[]>(value) ?? throw new JsonException("Expected a JSON string array.");
                if (args.Any(a => a is null || a.Contains('\0')))
                    throw new ArgumentException("Backend arguments must be strings without null characters.");
                foreach (var arg in args) startInfo.ArgumentList.Add(arg);
                break;
            case "render_RpcServerEnvironmentVariables":
                var env = JsonSerializer.Deserialize<Dictionary<string, string>>(value) ?? throw new JsonException("Expected a JSON object.");
                if (env.Any(e => string.IsNullOrWhiteSpace(e.Key) || e.Key.Contains('=') || e.Key.Contains('\0') || e.Value is null || e.Value.Contains('\0')))
                    throw new ArgumentException("Backend environment variables require valid names and string values without null characters.");
                foreach (var e in env) startInfo.Environment[e.Key] = e.Value;
                break;
        }
    }

    private static void AttachProcessLogging(Process process)
    {
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Log(e.Data, "CLI Renderer Stderr");
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Log(e.Data, "CLI Renderer Stdout");
        };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
    }

    private static IReadOnlyList<ExternalRpcClientAuthorization> GetPersistentAuthorizations() =>
        ExternalRpcAuthorizationStore.Read(
            ExternalRpcAuthorizationStore.GetPath(Path.Combine(MauiProgram.BasicDataPath, "RpcRequest"))).ToList();

    private string RegistrationPath => Path.Combine(MauiProgram.BasicDataPath, "RenderJobs", "worker.json");

    private bool TryConnectRegisteredWorker()
    {
        try
        {
            if (!File.Exists(RegistrationPath)) return false;
            var registration = System.Text.Json.JsonSerializer.Deserialize<WorkerRegistration>(File.ReadAllText(RegistrationPath));
            if (registration is null || string.IsNullOrWhiteSpace(registration.PipeName) || string.IsNullOrWhiteSpace(registration.Token)) return false;
            if (!string.IsNullOrWhiteSpace(registration.Kind) && !string.Equals(registration.Kind, "rpc-server", StringComparison.Ordinal)) return false;
            // An independent backend is project-scoped. Never attach to a
            // live worker that belongs to another project: doing so makes
            // preview requests resolve against the wrong timeline/assets.
            if (_projectRoot is not null
                && (string.IsNullOrWhiteSpace(registration.ProjectRoot)
                    || !SamePath(registration.ProjectRoot, _projectRoot))) return false;
            if (registration.ProcessId > 0)
            {
                using var process = Process.GetProcessById(registration.ProcessId);
                if (process.HasExited) return false;
            }
            _pipeName = registration.PipeName;
            _token = registration.Token;
            var transport = new NamedPipeRenderClientTransport(_pipeName, _token, _clientId, GetPersistentAuthorizations());
            var client = new RenderClient(transport, _clientId);
            _transport = transport;
            _client = client;
            WaitForServer(client, null);
            return true;
        }
        catch
        {
            try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _client = null;
            _transport = null;
            return false;
        }
    }

    private void SaveRegistration()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RegistrationPath)!);
            var registration = new WorkerRegistration
            {
                Kind = "rpc-server",
                PipeName = _pipeName,
                Token = _token,
                ProcessId = _process?.Id ?? 0,
                ProtocolVersion = RenderProtocol.PipeProtocolVersion,
                UpdatedAtUtc = DateTime.UtcNow,
                ProjectRoot = _projectRoot ?? string.Empty,
            };
            File.WriteAllText(RegistrationPath, System.Text.Json.JsonSerializer.Serialize(registration));
        }
        catch (Exception ex) { Log(ex, "Save render worker registration"); }
    }

    private void SaveRegistration(string kind, CliRenderProcessOptions options)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RegistrationPath)!);
            var registration = new WorkerRegistration
            {
                Kind = kind,
                PipeName = _pipeName,
                Token = _token,
                ProcessId = _process?.Id ?? 0,
                ProtocolVersion = RenderProtocol.PipeProtocolVersion,
                UpdatedAtUtc = DateTime.UtcNow,
                JobId = options.JobId,
                ProjectRoot = Path.GetFullPath(options.ProjectRoot),
                OutputPath = options.OutputPath,
                PreviewPath = options.PreviewPath ?? string.Empty,
            };
            File.WriteAllText(RegistrationPath, System.Text.Json.JsonSerializer.Serialize(registration));
        }
        catch (Exception ex) { Log(ex, "Save CLI render worker registration"); }
    }

    private static bool SamePath(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    internal static async Task ProbeAsync(IRenderClient client, CancellationToken cancellationToken)
    {
        var request = client.GetCapabilitiesAsync(cancellationToken).AsTask();
        try { await request.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            _ = request.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static void WaitForServer(IRenderClient client, Process? serverProcess, CancellationToken cancellationToken = default, Task? disconnected = null)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 20);
        Exception? lastError = null;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disconnected?.IsCompletedSuccessfully == true)
                throw new RenderWorkerExitedException("The projectFrameCut Render RPC service disconnected before connecting.", lastError);
            if (serverProcess?.HasExited == true)
                throw new RenderWorkerExitedException($"The projectFrameCut Render RPC server exited before connecting (exit code {serverProcess.ExitCode}). See log.", lastError);

            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probe.CancelAfter(TimeSpan.FromSeconds(2));
                ProbeAsync(client, probe.Token).GetAwaiter().GetResult();
                return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException)
            {
                lastError = ex;
                Thread.Sleep(50);
            }
        }

        throw new TimeoutException("Timed out waiting for the projectFrameCut Render RPC server.", lastError);
    }

    public async ValueTask DisposeAsync()
    {
        if (_independentWorker && _jobId is Guid jobId && (_process is not null
#if ANDROID
            || _androidProcess is not null
#endif
           ))
        {
            try { await CancelCliRenderAsync(jobId).ConfigureAwait(false); } catch { }
        }

        if (_client is not null)
        {
            try { await _client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _client = null;
        _transport = null;

        if (_directHost is not null)
        {
            await _directHost.DisposeAsync().ConfigureAwait(false);
            _directHost = null;
        }

#if ANDROID
        if (Interlocked.Exchange(ref _androidPreviewAudio, null) is { } previewAudio)
        {
            try { await previewAudio.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log(ex, "Dispose Android preview audio", this); }
        }
        if (_androidProcess is not null)
        {
            await _androidProcess.DisposeAsync().ConfigureAwait(false);
            _androidProcess = null;
        }
        if (_androidWorker is not null)
        {
            await _androidWorker.DisposeAsync().ConfigureAwait(false);
            _androidWorker = null;
        }
#endif

        if (_process is not null)
        {
            if (!_independentWorker)
            {
                try
                {
                    if (!_process.HasExited && !_process.WaitForExit(2000))
                        _process.Kill(entireProcessTree: true);
                }
                catch { }
            }
            _process.Dispose();
            _process = null;
        }
        _workerExitTask = null;
        _projectRoot = null;
        _independentWorker = false;
        _jobId = null;
        if (_editingRelayLifetime is { } relayLifetime)
        {
            using (relayLifetime)
            {
                await relayLifetime.CancelAsync().ConfigureAwait(false);
                try { await _editingRelay!.ConfigureAwait(false); }
                catch (OperationCanceledException) when (relayLifetime.IsCancellationRequested) { }
                catch (Exception ex) { Log(ex, "Close remote render state relay", this); }
            }
            _editingRelayLifetime = null;
            _editingRelay = null;
        }
    }

#if WINDOWS && DEBUG
    internal void CaptureThreadStacksBeforeRestart()
    {
        var process = _process;
        if (process is null) return;

        try
        {
            if (process.HasExited)
            {
                Log($"RPC process {process.Id} has already exited; thread stacks are unavailable.", "warning");
                return;
            }

            Log($"Capturing RPC timeout thread stacks before restart. PID={process.Id}.", "warning");
            var stacks = ProcessThreadStackCapture.Capture(process, "RPC timeout");
            string path = ProcessThreadStackCapture.SaveToLogDirectory(process.Id, "rpc-timeout", stacks.AllStacks);
            Log($"All RPC thread stacks for this timeout saved to {path}", "warning");
        }
        catch (Exception ex)
        {
            Log(ex, "capture RPC thread stacks before restart", this);
        }
    }
#endif

    /// <summary>
    /// Immediately terminates an external backend process or Android RPC
    /// service, then releases the transports and in-process resources owned by
    /// this manager.
    /// </summary>
    public async ValueTask ForceStopAsync()
    {
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
        }

#if ANDROID
        if (_androidWorker is not null)
        {
            try { await _androidWorker.ForceStopAsync().ConfigureAwait(false); } catch { }
            _androidWorker = null;
        }
#endif

        await DisposeAsync().ConfigureAwait(false);
    }

    private static async Task WaitForWorkerExitOrKillAsync(Process process, TimeSpan timeout)
    {
        try
        {
            if (process.HasExited) return;
            await process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
        }
        catch { }
    }

    private sealed class WorkerRegistration
    {
        public string Kind { get; set; } = string.Empty;
        public string PipeName { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public int ProtocolVersion { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public Guid JobId { get; set; }
        public string ProjectRoot { get; set; } = string.Empty;
        public string OutputPath { get; set; } = string.Empty;
        public string PreviewPath { get; set; } = string.Empty;
    }

    private static TimeSpan RemainingShutdownTime(DateTime deadline, TimeSpan cap)
    {
        var remaining = deadline - DateTime.UtcNow;
        var bounded = cap == TimeSpan.Zero ? remaining : (remaining < cap ? remaining : cap);
        return bounded > TimeSpan.Zero ? bounded : TimeSpan.FromMilliseconds(1);
    }
}

internal sealed class RenderWorkerExitedException(string message, Exception? innerException = null) : InvalidOperationException(message, innerException) { }

internal sealed record CliRenderProcessOptions
{
    public List<ProjectExternalSourceApproval> AllowedExternalSources { get; init; } = [];
    public Guid JobId { get; init; } = Guid.NewGuid();
    public required string ProjectRoot { get; init; }
    public string TimelineSource { get; init; } = "timeline";
    public string CacheRoot { get; init; } = string.Empty;
    public required string ProjectName { get; init; }
    public required string OutputPath { get; init; }
    public required string UserDataRoot { get; init; }
    public required string FFmpegLibraryPath { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int FrameRate { get; init; }
    public required string PixelFormat { get; init; }
    public required string Encoder { get; init; }
    public long? FinalVideoBitRate { get; init; }
    public int MaxParallelThreads { get; init; } = Environment.ProcessorCount;
    public bool AllowWorkerOversubscription { get; init; } = true;
    public int RenderAheadFrames { get; init; }
    public bool EnableMemoryBudget { get; init; }
    public long MaxBufferedBytes { get; init; }
    public bool EnableGpuBufferPoolLimit { get; init; } = true;
    public long GpuBufferPoolMaxBytes { get; init; } = HwAccelPictureSession.DefaultBufferPoolBytes;
    public int GcOption { get; init; }
    public bool EnableThreadAffinity { get; init; } = true;
    public int[] WorkerCPUCoreIndexs { get; init; } = [];

    public bool ReuseDynamicPreviewCache { get; init; }
    public bool EnableDeferredComposition { get; init; }
    public bool ChunkRender { get; init; }
    public uint? ChunkFrames { get; init; }
    public double? ChunkSeconds { get; init; }
    public bool ChunkResume { get; init; } = true;
    public bool ChunkKeepFiles { get; init; }
    public bool Background { get; init; }
    public required string TempPath { get; init; }
    public string? PreviewPath { get; init; }
    public bool UseHwAccelDecoder { get; init; } = true;
    public bool UseHwAccelEncoder { get; init; } = true;
    public bool WriteToVoid { get; init; }
}
