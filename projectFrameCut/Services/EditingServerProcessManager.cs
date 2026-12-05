using System.Diagnostics;
using System.Security.Cryptography;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
#if ANDROID
using projectFrameCut.Platforms.Android;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Rpc;
#endif

namespace projectFrameCut.Services;

internal sealed class EditingServerProcessManager(string projectRoot) : IAsyncDisposable
{
    private EditingServerHost? _directHost;
    private Process? _process;
    private EditingClient? _client;
    private CancellationTokenSource? _listenerLifetime;
    private Task? _listener;
    private volatile bool _stopping;
#if ANDROID
    private AndroidProjectWorker? _androidProcess;
    private AndroidRenderWorkerController? _androidService;
#endif

    public Task? WorkerExitTask { get; private set; }

    public string ProjectRoot { get; } = ProjectOpenLock.Canonicalize(projectRoot);
    public EditingClient Client => _client ?? throw new InvalidOperationException("Editing RPC has not started.");
    public EditingPipeEndpoint? RenderEndpoint { get; private set; }

    public static bool SupportsCliEditingProcess
    {
        get
        {
#if WINDOWS || LINUX || MACOS || HEADLESS
            return !SettingsManager.IsBoolSettingTrue("editing_ForceDirectTransport");
#else
            return false;
#endif
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        var render = new EditingPipeEndpoint($"projectFrameCut-editing-render-{id}", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
#if ANDROID
        var mode = AndroidProjectWorker.Mode;
        if (mode != AndroidProjectWorkerMode.InProcess)
        {
            var gui = new EditingPipeEndpoint(AndroidRenderWorkerController.CreateSocketPath(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), UnixSocket: true);
            if (mode == AndroidProjectWorkerMode.MultiProcess)
            {
                _androidProcess = await AndroidProjectWorker.StartAsync(AndroidWorkerRole.Editing, ProjectRoot, ct,
                    editingToken: render.Token).ConfigureAwait(false);
                gui = gui with { Token = _androidProcess.Token, LoopbackPort = _androidProcess.GuiPort };
                render = render with { LoopbackPort = _androidProcess.EditingRenderPort };
            }
            else
            {
                render = render with { PipeName = AndroidRenderWorkerController.CreateSocketPath(), UnixSocket = true };
                _androidService = AndroidRenderWorkerController.StartEditingWorker(gui, render, ProjectRoot);
            }
            var transport = gui.LoopbackPort is int port
                ? new UnixSocketRenderClientTransport(port, gui.Token, "projectFrameCut-editor")
                : new UnixSocketRenderClientTransport(gui.PipeName, gui.Token, "projectFrameCut-editor");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            var client = new EditingClient(transport, "projectFrameCut-editor");
            _client = client;
            while (true)
            {
                try
                {
                    await client.GetCapabilitiesAsync(startup.Token).ConfigureAwait(false);
                    break;
                }
                catch (System.Net.Sockets.SocketException) when (!startup.IsCancellationRequested)
                {
                    if (_androidService?.Disconnected.IsCompleted == true) throw;
                    await Task.Delay(80, startup.Token).ConfigureAwait(false);
                }
            }
            var processExit = _androidProcess?.Exit ?? _androidService?.Disconnected;
            WorkerExitTask = processExit is null ? transport.Disconnected : Task.WhenAny(processExit, transport.Disconnected);
            RenderEndpoint = render;
            return;
        }
#endif
        if (!SupportsCliEditingProcess)
        {
            _directHost = new(ProjectRoot, MauiProgram.DataPath, projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance);
            _client = _directHost.ConnectGui();
            if (RenderServerProcessManager.SupportsCliRenderProcess)
            {
#if ANDROID
                render = render with { PipeName = Platforms.Android.AndroidRenderWorkerController.CreateSocketPath(), UnixSocket = true };
#endif
                _listenerLifetime = new();
                _listener = _directHost.ListenForRenderAsync(render, _listenerLifetime.Token);
                if (_listener.IsCompleted) await _listener.ConfigureAwait(false);
                RenderEndpoint = render;
            }
            return;
        }
#if WINDOWS || LINUX || MACOS || HEADLESS
        var gui = new EditingPipeEndpoint($"projectFrameCut-editing-gui-{id}", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        List<Exception> failures = [];
        foreach (var executable in CliProcessLauncher.GetExecutableCandidates("editing"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var noConsole = !SettingsManager.IsBoolSettingTrue("render_RpcServerShowConsole");
                var info = CliProcessLauncher.CreateStartInfo(executable, noConsole);
                foreach (var arg in new[]
                {
                    "editing_server", $"--guiPipe={gui.PipeName}", $"--guiToken={gui.Token}", $"--renderPipe={render.PipeName}",
                    $"--renderToken={render.Token}", $"--dataRoot={MauiProgram.BasicDataPath}", $"--userDataRoot={MauiProgram.DataPath}",
                    $"--projectRoot={ProjectRoot}", $"--parentPid={Environment.ProcessId}"
                }) info.ArgumentList.Add(arg);
#if WINDOWS
                info.ArgumentList.Add("--forceRouteToCLI");
                info.ArgumentList.Add("--workerMode");
#endif
                _stopping = false;
                _process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start the editing worker.");
                ProcessPriorityBoost.RaiseToHighest(_process);
                var process = _process;
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                process.Exited += (_, _) =>
                {
                    exited.TrySetResult();
                    if (!_stopping) Logger.Log("The editing RPC worker exited unexpectedly.", "warn");
                };
                process.EnableRaisingEvents = true;
                WorkerExitTask = exited.Task;
                if (noConsole)
                {
                    process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Logger.Log(e.Data, "error"); };
                    process.OutputDataReceived += (_, _) => { };
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();
                }
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startup.CancelAfter(TimeSpan.FromSeconds(15));
                var connected = ConnectAsync(gui, startup.Token);
                if (await Task.WhenAny(connected, exited.Task).ConfigureAwait(false) == exited.Task)
                {
                    startup.Cancel();
                    try { await connected.ConfigureAwait(false); }
                    catch (Exception ex) { throw new InvalidOperationException($"The editing worker exited during startup ({process.ExitCode}).", ex); }
                    throw new InvalidOperationException($"The editing worker exited during startup ({process.ExitCode}).");
                }
                await connected.ConfigureAwait(false);
                RenderEndpoint = render;
                return;
            }
            catch (Exception ex)
            {
                await StopProcessAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Logger.Log(ex, $"Start editing worker '{executable}'", this);
                failures.Add(ex);
            }
        }
        throw new InvalidOperationException("Unable to start the editing RPC worker.", new AggregateException(failures));
#endif
    }

    private async Task ConnectAsync(EditingPipeEndpoint endpoint, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _client ??= EditingClient.Connect(endpoint, "projectFrameCut-editor");
            try
            {
                await _client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (RenderPipeException) when (!ct.IsCancellationRequested)
            {
                await _client.DisposeAsync().ConfigureAwait(false);
                _client = null;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    public EditingClient CreateRenderClient() => _directHost?.ConnectRender()
        ?? EditingClient.Connect(RenderEndpoint ?? throw new InvalidOperationException("Editing render endpoint is unavailable."), "projectFrameCut-render");

    private async ValueTask StopProcessAsync()
    {
        _stopping = true;
        WorkerExitTask = null;
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
        if (_process is not { } process) return;
        _process = null;
        using (process)
        {
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _client.CloseProjectAsync(timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Close editing RPC project session"); }
        }
        try { await StopProcessAsync().ConfigureAwait(false); }
        finally
        {
#if ANDROID
            if (_androidProcess is not null) await _androidProcess.DisposeAsync().ConfigureAwait(false);
            if (_androidService is not null) await _androidService.DisposeAsync().ConfigureAwait(false);
#endif
            if (_listenerLifetime is not null)
            {
                _listenerLifetime.Cancel();
                try { await _listener!.ConfigureAwait(false); }
                catch (OperationCanceledException) when (_listenerLifetime.IsCancellationRequested) { }
                catch (Exception ex) { Logger.Log(ex, "Stop editing render listener"); }
                _listenerLifetime.Dispose();
            }
            if (_directHost is not null) await _directHost.DisposeAsync().ConfigureAwait(false);
        }
    }
}
