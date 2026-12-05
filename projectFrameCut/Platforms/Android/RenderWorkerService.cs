using projectFrameCut.Rpc;
#if ANDROID
using projectFrameCut.Editing;
using Android.App;
using Android.Content;
using Android.OS;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using System.Collections.Concurrent;
using System.Text.Json;

namespace projectFrameCut.Platforms.Android;

[Service(
    Name = "com.hexadecimal0x12e.projectFrameCut.RenderWorkerService",
    Exported = false,
    Process = ":renderworker")]
public sealed class RenderWorkerService : Service
{
    private const string NotificationChannelId = "projectframecut-render-worker";
    private const int ForegroundNotificationId = 4100;
    internal const string ActionNotificationCancelRequest = "com.hexadecimal0x12e.projectframecut.action.NOTIFICATION_CANCEL_REQUEST";
    internal const string ActionNotificationCancelConfirm = "com.hexadecimal0x12e.projectframecut.action.NOTIFICATION_CANCEL_CONFIRM";
    internal const string ActionNotificationCancelDismiss = "com.hexadecimal0x12e.projectframecut.action.NOTIFICATION_CANCEL_DISMISS";
    internal const string ExtraJobId = "jobId";
    private readonly ConcurrentDictionary<string, WorkerHost> _workers = new(StringComparer.Ordinal);
    private readonly Binder _binder = new();

    private static string _workingProjectName = string.Empty;
    private bool _localizationInitialized;

    public override void OnCreate()
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            if (e.ExceptionObject is Exception ex) Log(ex, "Unhandled exception in RenderWorkerService");
        };

        // Handle Android runtime (Java/Managed interop) layer exceptions
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (sender, e) =>
        {
            Log(e.Exception, "Unhandled Android runtime exception in RenderWorkerService");
        };

        base.OnCreate();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        ProcessPriorityBoost.RaiseToHighest(process);
        EnsureNotificationChannel();
    }

    public override IBinder OnBind(Intent? intent)
    {
        return _binder;
    }

    public override bool OnUnbind(Intent? intent)
    {
        foreach (var item in _workers.Where(static item => !item.Value.Independent).ToArray())
            StopWorker(item.Key);
        return base.OnUnbind(intent);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!_localizationInitialized)
        {
            MauiProgram.InitializeWorkerLocalization(
                intent?.GetStringExtra(AndroidRenderWorkerController.ExtraLocale));
            _localizationInitialized = true;
        }
        StartForeground(ForegroundNotificationId, BuildNotification(Localized.DraftPage_RenderWorkerWorking(_workingProjectName ?? "Unknown")));
        if (intent is null) return StartCommandResult.RedeliverIntent;

        if (intent.Action is ActionNotificationCancelRequest or ActionNotificationCancelConfirm or ActionNotificationCancelDismiss)
        {
            _ = HandleNotificationActionAsync(intent);
            return StartCommandResult.NotSticky;
        }

        if (string.Equals(intent.Action, AndroidRenderWorkerController.ActionStopWorker, StringComparison.Ordinal))
        {
            StopWorker(intent.GetStringExtra(AndroidRenderWorkerController.ExtraSocketPath));
            return StartCommandResult.NotSticky;
        }

        StartFromIntent(intent);
        return intent.GetBooleanExtra(AndroidRenderWorkerController.ExtraIndependent, false)
            ? StartCommandResult.RedeliverIntent
            : StartCommandResult.NotSticky;
    }

    private void StartFromIntent(Intent intent)
    {
        var socketPath = intent.GetStringExtra(AndroidRenderWorkerController.ExtraSocketPath);
        var token = intent.GetStringExtra(AndroidRenderWorkerController.ExtraToken);
        if (string.IsNullOrWhiteSpace(socketPath) || string.IsNullOrWhiteSpace(token)) return;
        if (_workers.ContainsKey(socketPath)) return;
        if (intent.GetStringExtra(AndroidRenderWorkerController.ExtraPluginWorker) is { } endpoint &&
            JsonSerializer.Deserialize<AndroidWorkerEndpoint>(endpoint) is { } pluginHost)
            AndroidPluginWorkerHost.SetRenderWorkerEndpoint(pluginHost);

        var dataRoot = intent.GetStringExtra(AndroidRenderWorkerController.ExtraDataRoot);
        projectFrameCut.Shared.ProjectCachePaths.Configure(intent.GetStringExtra(projectFrameCut.Shared.ProjectCachePaths.EnvironmentKey));
        if (string.IsNullOrWhiteSpace(dataRoot)) dataRoot = MauiProgram.BasicDataPath;
        var ffmpegRoot = intent.GetStringExtra(AndroidRenderWorkerController.ExtraFfmpegRoot) ?? string.Empty;
        var independent = intent.GetBooleanExtra(AndroidRenderWorkerController.ExtraIndependent, false);
        var optionsJson = intent.GetStringExtra(AndroidRenderWorkerController.ExtraRenderOptions);
        var projectName = intent.GetStringExtra(AndroidRenderWorkerController.ProjectNameOption) ?? string.Empty;
        var projectRoot = intent.GetStringExtra(AndroidRenderWorkerController.ExtraProjectRoot);
        var userDataRoot = intent.GetStringExtra(AndroidRenderWorkerController.ExtraUserDataRoot) ?? dataRoot;
        var editingPath = intent.GetStringExtra(AndroidRenderWorkerController.ExtraEditingPipe);
        var editingToken = intent.GetStringExtra(AndroidRenderWorkerController.ExtraEditingToken);
        var editing = editingPath is not null && editingToken is not null ? new EditingPipeEndpoint(editingPath, editingToken, UnixSocket: true) : null;
        var editingServer = intent.GetBooleanExtra(AndroidRenderWorkerController.ExtraEditingServer, false);
        var privateRender = intent.GetBooleanExtra(AndroidRenderWorkerController.ExtraPrivateRender, false);

        var host = new WorkerHost(socketPath, independent, token);
        if (!_workers.TryAdd(socketPath, host)) return;
        host.Task = independent && !string.IsNullOrWhiteSpace(optionsJson)
            ? Task.Run(() => RunRenderTaskAsync(host, token, dataRoot, optionsJson))
            : editingServer
                ? Task.Run(() => RunEditingWorkerAsync(host, projectRoot, dataRoot, userDataRoot, ffmpegRoot, editing))
                : Task.Run(() => RunEditorWorkerAsync(host, token, dataRoot, ffmpegRoot, projectName, editing, privateRender));
        _ = host.Task.ContinueWith(
            task =>
            {
                if (task.Exception is { } ex) Log(ex, "run Android service worker");
                WorkerFinished(socketPath);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task RunEditingWorkerAsync(WorkerHost host, string? projectRoot, string dataRoot,
        string userDataRoot, string ffmpegRoot, EditingPipeEndpoint? render)
    {
        ArgumentNullException.ThrowIfNull(render);
        CLIProgram.InitializeRenderRuntime(dataRoot, ffmpegRoot);
        await using var editing = new EditingServerHost(projectRoot, userDataRoot, EditingEffectRuntime.Instance);
        await editing.RunAsync(new(host.SocketPath, host.Token, UnixSocket: true), render, null, host.Cancellation.Token).ConfigureAwait(false);
    }

    private static async Task RunEditorWorkerAsync(WorkerHost host, string token, string dataRoot, string ffmpegRoot, string projectName,
        EditingPipeEndpoint? editing, bool privateRender)
    {
        _workingProjectName = projectName;
        CLIProgram.InitializeRenderRuntime(dataRoot, ffmpegRoot);
        await using var editingState = editing is null ? null : new EditingStateClient(EditingClient.Connect(editing, "projectFrameCut-render"));
        await using var backend = new RenderBackendService(
            stateRoot: privateRender ? null : dataRoot,
            completionSink: RenderCompletionNotifier.Notify,
            progressSink: RenderCompletionNotifier.NotifyProgress,
            previewAudioSinkFactory: PreviewAudioSinkFactory.Instance, editing: editingState);
        await new UnixSocketRenderServer(new RenderRpcService.EditorRpcService(backend))
            .RunAsync(host.SocketPath, token, host.Cancellation.Token)
            .ConfigureAwait(false);
    }

    private async Task RunRenderTaskAsync(WorkerHost host, string token, string dataRoot, string optionsJson)
    {
        var options = JsonSerializer.Deserialize<CliRenderProcessOptions>(optionsJson)
            ?? throw new InvalidDataException("Android render worker options are invalid.");
        PersistRegistration(host.SocketPath, token, dataRoot, options);
        string[] args = [.. AndroidRenderCommand.Build(options, shell: false), $"--dataRoot={dataRoot}", $"--rpcSocket={host.SocketPath}",
            $"--rpcToken={token}", $"--locale={Localized._LocaleId_}", "--consoleLog"];
        var statePath = Path.Combine(dataRoot, "RenderJobs", $"cli-{options.JobId:N}.json");
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(host.Cancellation.Token);
        var monitorTask = MonitorProgressAsync(statePath, options.ProjectName, monitorCancellation.Token);
        try
        {
            _ = await Task.Run(() => CLIProgram.CLIMain(args), host.Cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            monitorCancellation.Cancel();
            try { await monitorTask.ConfigureAwait(false); } catch (System.OperationCanceledException) { }
        }
    }

    private async Task MonitorProgressAsync(string statePath, string projectName, CancellationToken cancellationToken)
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(statePath))
                {
                    var job = JsonSerializer.Deserialize<RenderJob>(File.ReadAllText(statePath));
                    if (job is not null)
                    {
                        var text = job.State is RenderJobState.Queued or RenderJobState.Running
                            ? $"{projectName}: {job.Progress:P0}"
                            : $"{projectName}: {job.State}";
                        manager?.Notify(ForegroundNotificationId, BuildNotification(text));
                    }
                }
            }
            catch { }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void PersistRegistration(string socketPath, string token, string dataRoot, CliRenderProcessOptions options)
    {
        try
        {
            var path = Path.Combine(dataRoot, "RenderJobs", "worker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                Kind = "android-render",
                PipeName = socketPath,
                Token = token,
                ProcessId = global::Android.OS.Process.MyPid(),
                ProtocolVersion = RenderProtocol.PipeProtocolVersion,
                UpdatedAtUtc = DateTime.UtcNow,
                options.JobId,
                options.ProjectRoot,
                options.OutputPath,
            }));
        }
        catch (Exception ex) { Log(ex, "Persist Android render worker registration"); }
    }

    private async Task HandleNotificationActionAsync(Intent intent)
    {
        if (!Guid.TryParse(intent.GetStringExtra(ExtraJobId), out var jobId)) return;

        foreach (var host in _workers.Values)
        {
            var job = await host.GetJobAsync(jobId).ConfigureAwait(false);
            if (job is null) continue;

            switch (intent.Action)
            {
                case ActionNotificationCancelRequest:
                    if (job.State is RenderJobState.Completed or RenderJobState.Failed or RenderJobState.Canceled)
                        RenderCompletionNotifier.Notify(job);
                    else
                        RenderCompletionNotifier.NotifyCancelConfirmation(job);
                    return;
                case ActionNotificationCancelConfirm:
                    var canceled = await host.CancelJobAsync(jobId).ConfigureAwait(false);
                    if (canceled is not null)
                    {
                        if (canceled.State is RenderJobState.Completed or RenderJobState.Failed or RenderJobState.Canceled)
                            RenderCompletionNotifier.Notify(canceled);
                        else
                            RenderCompletionNotifier.NotifyProgress(canceled, force: true);
                    }
                    return;
                case ActionNotificationCancelDismiss:
                    if (job.State is RenderJobState.Completed or RenderJobState.Failed or RenderJobState.Canceled)
                        RenderCompletionNotifier.Notify(job);
                    else
                        RenderCompletionNotifier.NotifyProgress(job, force: true);
                    return;
            }
        }
    }

    private void StopWorker(string? socketPath)
    {
        if (string.IsNullOrWhiteSpace(socketPath)) return;
        if (_workers.TryRemove(socketPath, out var host)) host.Dispose();
        StopWhenIdle();
    }

    private void WorkerFinished(string socketPath)
    {
        if (_workers.TryRemove(socketPath, out var host)) host.Dispose();
        Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(StopWhenIdle);
    }

    private void StopWhenIdle()
    {
        if (!_workers.IsEmpty) return;
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        foreach (var host in _workers.Values) host.Dispose();
        _workers.Clear();
        AndroidPluginWorkerHost.ReleaseRenderWorkerEndpoint();
        _binder.Dispose();
        base.OnDestroy();
    }

    private void EnsureNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(
            NotificationChannelId,
            "Rendering",
            NotificationImportance.Low)
        {
            Description = "Keeps projectFrameCut render workers alive while rendering.",
        });
    }

    private Notification BuildNotification(string text)
    {
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, NotificationChannelId)
            : new Notification.Builder(this);
        return builder
            .SetContentTitle("projectFrameCut")
            .SetContentText(text)
            .SetSmallIcon(ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .Build();
    }

    private sealed class WorkerHost(string socketPath, bool independent, string token) : IDisposable
    {
        public string SocketPath { get; } = socketPath;
        public string Token { get; } = token;
        public bool Independent { get; } = independent;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task? Task { get; set; }

        public async Task<RenderJob?> GetJobAsync(Guid jobId)
        {
            try
            {
                await using var client = CreateClient();
                return await client.GetJobStatusAsync(jobId).ConfigureAwait(false);
            }
            catch { return null; }
        }

        public async Task<RenderJob?> CancelJobAsync(Guid jobId)
        {
            try
            {
                await using var client = CreateClient();
                return await client.CancelJobAsync(jobId).ConfigureAwait(false);
            }
            catch { return null; }
        }

        private RenderClient CreateClient()
            => new(new UnixSocketRenderClientTransport(SocketPath, Token, $"notification-{Guid.NewGuid():N}"));

        public void Dispose()
        {
            try { Cancellation.Cancel(); } catch { }
            Cancellation.Dispose();
        }
    }
}
#endif
