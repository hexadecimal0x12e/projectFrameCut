using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Rpc;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace projectFrameCut.Platforms.Android;

internal enum AndroidProjectWorkerMode { Service, MultiProcess, InProcess }

internal sealed class AndroidProjectWorker(string root, string logPath) : IAsyncDisposable
{
    internal const string ModeSetting = "AndroidProjectWorkerMode";
    internal const string LaunchMethodSetting = "AndroidProjectWorkerLaunchMethod";
    private static readonly Lazy<AndroidProjectWorkerMode> ActiveMode = new(() => ConfiguredMode);
    private AndroidWorkerConnection? _host;
    private Action? _closeHost;
    private Guid _sessionId;
    private global::Java.Lang.Process? _process;
    private Stream? _input;
    private Task<int>? _processExit;
    private int _disposed;

    internal string Root { get; } = root;
    internal string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal int GuiPort { get; private set; }
    internal int? EditingRenderPort { get; private set; }
    internal Task? Exit => _processExit is { } exit ? exit : _host?.Completion;

    internal static AndroidProjectWorkerMode Mode => ActiveMode.Value;

    internal static AndroidProjectWorkerMode ConfiguredMode =>
        Enum.TryParse<AndroidProjectWorkerMode>(SettingsManager.GetSetting(ModeSetting), out var mode) && Enum.IsDefined(mode)
            ? mode
            : SettingsManager.IsBoolSettingTrue("render_ForceDirectRenderTransport") ? AndroidProjectWorkerMode.InProcess : AndroidProjectWorkerMode.Service;

    internal static AndroidWorkerLaunchMethod ConfiguredLaunchMethod =>
        Enum.TryParse<AndroidWorkerLaunchMethod>(SettingsManager.GetSetting(LaunchMethodSetting), out var method) && Enum.IsDefined(method)
            ? method : AndroidWorkerLaunchMethod.BuiltIn;

    internal static async Task<AndroidProjectWorker> StartAsync(AndroidWorkerRole role, string? projectRoot,
        CancellationToken cancellationToken, int? editingPort = null, string? editingToken = null,
        bool privateRender = false, string[]? renderArguments = null)
    {
        var preferred = ConfiguredLaunchMethod;
        string? failure = null;
        if (preferred != AndroidWorkerLaunchMethod.Adb)
        {
            try { return await AttemptAsync(preferred, null, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log(ex, $"Start Android {role} worker through {preferred}");
                failure = ex.Message;
            }
        }
        return await AndroidWorkerLaunchPage.ShowAsync(AttemptAsync, cancellationToken, preferred, failure)
            .ConfigureAwait(false);

        async Task<AndroidProjectWorker> AttemptAsync(AndroidWorkerLaunchMethod method, Func<string, Task>? showAdb, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            var builtIn = method == AndroidWorkerLaunchMethod.BuiltIn;
            string? entry = null;
            AndroidProjectWorker worker;
            if (builtIn)
            {
                if (RequiresSeparateHost(projectRoot))
                    throw new InvalidOperationException(SettingsManager.SettingLocalizedResources.AndroidProjectWorker_RequiresExternalHost);
                entry = await AndroidBuiltInProjectWorker.ResolveEntryAsync(ct).ConfigureAwait(false);
                var cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
                    ?? throw new IOException("The Android worker cache directory is unavailable.");
                var logDirectory = Path.Combine(cache, "project-worker-logs");
                Directory.CreateDirectory(logDirectory);
                worker = new(Path.Combine(AndroidBuiltInProjectWorker.FilesPath, "project-workers", "sessions", id.ToString("N")),
                    Path.Combine(logDirectory, id.ToString("N") + ".log"));
            }
            else
            {
                var (host, close) = await AndroidPluginWorkerHost.StartProjectHostAsync(method, showAdb, ct).ConfigureAwait(false);
                worker = new(Path.Combine(host.SessionDirectory, id.ToString("N")), host.LogPath)
                {
                    _host = host,
                    _closeHost = close,
                    _sessionId = id,
                };
            }

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                Directory.CreateDirectory(worker.Root);
                var options = new AndroidProjectWorkerOptions(worker.Root, worker.Token, MauiProgram.BasicDataPath,
                    MauiProgram.DataPath, projectRoot, ProjectCachePaths.RedirectRoot, Localized._LocaleId_,
                    editingPort, editingToken, privateRender, renderArguments,
                    builtIn ? null : await PluginPackageSecurityService.GetAndroidWorkerPluginApprovalsAsync(startup.Token).ConfigureAwait(false),
                    builtIn ? null : (await PluginService.GetDevelopmentRootCertificatesAsync().ConfigureAwait(false)).Select(root => root.CertificateDerBase64).ToArray());
                var data = JsonSerializer.SerializeToUtf8Bytes(options);
                if (builtIn)
                {
                    var process = AndroidBuiltInProjectWorker.Start(entry!, worker.Root, worker.LogPath, role);
                    worker._process = process;
                    worker._processExit = Task.Run(process.WaitFor);
                    worker._input = process.OutputStream ?? throw new IOException("The Android worker stdin is unavailable.");
                    await worker._input.WriteAsync(Encoding.ASCII.GetBytes(Convert.ToBase64String(data) + "\n"), startup.Token).ConfigureAwait(false);
                    await worker._input.FlushAsync(startup.Token).ConfigureAwait(false);
                }
                else
                {
                    await File.WriteAllBytesAsync(Path.Combine(worker.Root, "request.json"), data, startup.Token).ConfigureAwait(false);
                    await worker.SendSupervisorRequestAsync(new(AndroidWorkerOperation.Start, id,
                        PackageHash: Convert.ToHexString(SHA256.HashData(data)), Role: role), startup.Token).ConfigureAwait(false);
                }

                await worker.WaitForReadinessAsync(role, editingToken, startup.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return worker;
            }
            catch (Exception ex)
            {
                var exit = worker._processExit is { IsCompletedSuccessfully: true } exited
                    ? $"\nAndroid worker exit code: {exited.Result}." : string.Empty;
                var detail = worker.ReadFailureDetail();
                await worker.DisposeAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (startup.IsCancellationRequested)
                    throw new TimeoutException($"{SettingsManager.SettingLocalizedResources.Plugin_AndroidWorker_Timeout}{exit}{detail}", ex);
                throw new IOException($"{ex.Message}{exit}{detail}", ex);
            }
        }
    }

    private string LogPath { get; } = logPath;

    private async Task SendSupervisorRequestAsync(AndroidWorkerRequest request, CancellationToken cancellationToken)
    {
        var pending = _host!.SendAsync(request, cancellationToken);
        try { await pending.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            // Each project fallback owns its connection, so an interrupted request can close it.
            _host.Close();
            _ = pending.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static bool RequiresSeparateHost(string? projectRoot) =>
        (!SettingsManager.IsBoolSettingTrue("DisablePluginEngine") && !File.Exists(Path.Combine(MauiProgram.BasicDataPath, "noplugin.flag")) &&
            PluginService.ReadPluginItems().Any(item => item.Enabled && !item.ShouldRemove && !item.IsMsixExtension)) ||
        (projectRoot is not null && ProjectExternalSourceService.GetApprovals(projectRoot).Count > 0);

    private async Task WaitForReadinessAsync(AndroidWorkerRole role, string? editingToken, CancellationToken cancellationToken)
    {
        const string probe = "projectFrameCut-worker-probe";
        GuiPort = await WaitForPortAsync("gui", cancellationToken).ConfigureAwait(false);
        if (role == AndroidWorkerRole.Editing)
        {
            await using var gui = EditingClient.Connect(new(string.Empty, Token) { LoopbackPort = GuiPort }, probe);
            await gui.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            EditingRenderPort = await WaitForPortAsync("render", cancellationToken).ConfigureAwait(false);
            await using var render = EditingClient.Connect(new(string.Empty, editingToken!) { LoopbackPort = EditingRenderPort }, probe);
            await render.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using var client = new RenderClient(new UnixSocketRenderClientTransport(GuiPort, Token, probe), probe);
            await RenderServerProcessManager.ProbeAsync(client, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<int?> TryReadPortAsync(string name, CancellationToken cancellationToken)
    {
        var path = AndroidWorkerProtocol.GetPortPath(Root, name);
        if (!File.Exists(path)) return null;
        return int.TryParse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
            NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535 ? port : null;
    }

    private async Task<int> WaitForPortAsync(string name, CancellationToken cancellationToken)
    {
        var exitPath = Path.Combine(Root, "exit");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_processExit?.IsCompleted == true)
                throw new IOException($"Android worker exited with code {await _processExit.ConfigureAwait(false)}.");
            if (File.Exists(exitPath))
                throw new IOException($"Android worker exited with code {await File.ReadAllTextAsync(exitPath, cancellationToken).ConfigureAwait(false)}.");
            if (_host is { IsConnected: false })
                throw new IOException("The Android worker supervisor disconnected.");
            if (await TryReadPortAsync(name, cancellationToken).ConfigureAwait(false) is int port)
                return port;
            await Task.Delay(80, cancellationToken).ConfigureAwait(false);
        }
    }

    private string ReadFailureDetail()
    {
        try
        {
            if (!File.Exists(LogPath)) return string.Empty;
            using var file = File.OpenRead(LogPath);
            if (_process is null)
                file.Seek(Math.Max(0, file.Length - 4096), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            if (_process is not null) return $"\n{reader.ReadLine()}\n{LogPath}";
            return "\n" + reader.ReadToEnd().Trim();
        }
        catch (IOException) { return string.Empty; }
        catch (UnauthorizedAccessException) { return string.Empty; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_host is { IsConnected: true })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                await SendSupervisorRequestAsync(new(AndroidWorkerOperation.Stop, _sessionId), timeout.Token).ConfigureAwait(false);
            }
            if (_process is not null)
            {
                try { _input?.Dispose(); }
                catch (Exception ex) { Log(ex, "close Android project worker stdin"); }
                if (_processExit is not null)
                {
                    try { await _processExit.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        _process.DestroyForcibly();
                        await _processExit.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                }
                else _process.DestroyForcibly();
            }
        }
        catch (Exception ex) { Log(ex, "stop Android project worker"); }
        finally
        {
            _closeHost?.Invoke();
            _process?.Dispose();
            AndroidPluginWorkerHost.DeleteSessionDirectory(Root);
        }
    }
}
