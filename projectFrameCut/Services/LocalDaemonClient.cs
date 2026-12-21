using System.Diagnostics;
using projectFrameCut.Editing;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

internal sealed class DaemonServerConnection(DaemonDescriptor descriptor) : IProjectServerConnection
{
    public ProjectServerManifest? Manifest { get; } = new(descriptor.ServerId, descriptor.DisplayName, []);
    public Guid CacheServerId => descriptor.ServerId;
    public string Name => descriptor.DisplayName;
    public string Token => descriptor.Token;
    public IEnumerable<Uri> Addresses => [];
    public bool IsLocalDaemon => true;

    public DaemonDescriptor Descriptor => descriptor;

    public IRenderTransport Connect(string route, string clientId, string? token = null) =>
        new DaemonRouteTransport(descriptor, route, token);
}

internal static class LocalDaemon
{
    public static bool IsSupportedPlatform => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DaemonServerConnection? _connection;
    private static int _hostProcessMonitoringActive;
    private static int _crashRestartTargetActive;

    /// <summary>
    /// Set by the --noDaemon command line switch to ignore any running daemon for the current run.
    /// </summary>
    internal static bool Disabled { get; set; }

    internal static bool IsEnabled =>
#if WINDOWS || LINUX
        !Disabled && SettingsManager.IsBoolSettingTrueOrDefault("daemon_UseLocalDaemon", true);
#else
        false;
#endif

    internal static bool IsCrashRestartTargetActive => Volatile.Read(ref _crashRestartTargetActive) != 0;

    internal static void SetCrashRestartTargetActive(bool active) =>
        Volatile.Write(ref _crashRestartTargetActive,
            active && Volatile.Read(ref _hostProcessMonitoringActive) != 0 ? 1 : 0);

    internal static async Task<DaemonServerConnection> EnsureStartedAsync(CancellationToken ct = default, int? hostProcessId = null,
        string? projectIdentifier = null)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is not null && await PingAsync(_connection, ct).ConfigureAwait(false))
            {
                if (hostProcessId.HasValue) await RegisterHostProcessAsync(_connection, hostProcessId.Value, projectIdentifier, ct).ConfigureAwait(false);
                return _connection;
            }
            _connection = null;
            var root = MauiProgram.BasicDataPath;
            var descriptor = await DaemonDescriptor.ReadAsync(root, ct).ConfigureAwait(false);
            if (descriptor is not null && !IsAlive(descriptor.ProcessId))
            {
                DaemonDescriptor.Delete(root);
                descriptor = null;
            }
            // The startup task may have already launched the daemon; give its pipe a moment to bind.
            for (int attempt = 0; descriptor is not null && attempt < 10; attempt++)
            {
                var existing = new DaemonServerConnection(descriptor);
                if (await PingAsync(existing, ct, 2).ConfigureAwait(false))
                {
                    _connection = existing;
                    if (hostProcessId.HasValue) await RegisterHostProcessAsync(existing, hostProcessId.Value, projectIdentifier, ct).ConfigureAwait(false);
                    return existing;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
                descriptor = await DaemonDescriptor.ReadAsync(root, ct).ConfigureAwait(false);
            }

            await Task.Run(() => Spawn(hostProcessId), ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                descriptor = await DaemonDescriptor.ReadAsync(root, timeout.Token).ConfigureAwait(false);
                if (descriptor is not null)
                {
                    var connection = new DaemonServerConnection(descriptor);
                    if (await PingAsync(connection, timeout.Token).ConfigureAwait(false))
                    {
                        _connection = connection;
                        if (hostProcessId.HasValue) await RegisterHostProcessAsync(connection, hostProcessId.Value, projectIdentifier, timeout.Token).ConfigureAwait(false);
                        return connection;
                    }
                }
                await Task.Delay(150, timeout.Token).ConfigureAwait(false);
            }
        }
        finally { Gate.Release(); }
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static async Task RegisterHostProcessAsync(DaemonServerConnection connection, int processId, string? projectIdentifier, CancellationToken ct)
    {
        try
        {
#if WINDOWS
            var appUserModelId = WinUI.App.IsPackaged() ? $"{WinUI.App.GetPackageFamilyName()}!App" : "";
#else
            const string appUserModelId = "";
#endif
            await using var transport = connection.Connect("projects", $"daemon-host-{Guid.NewGuid():N}");
            var request = new RenderRequestEnvelope
            {
                RequestId = Guid.NewGuid(),
                ClientId = "daemon-host",
                OperationCode = (int)DaemonOperation.SetHostProcess,
                Payload = RenderRpcSerializer.Serialize(new DaemonHostProcessRequest
                {
                    ProcessId = processId,
                    ProjectIdentifier = projectIdentifier ?? "",
                    AppUserModelId = appUserModelId,
                    ExecutablePath = Environment.ProcessPath ?? "",
                    ClearProjectIdentifier = projectIdentifier is not null && projectIdentifier.Length == 0,
                }),
            };
            var response = await transport.SendAsync(request, ct).ConfigureAwait(false);
            if (response.RequestId != request.RequestId) throw new IOException("Daemon host registration response request ID mismatch.");
            if (response.Error is { Code: RenderErrorCode.Unsupported })
            {
                Logger.Log("The running local daemon does not support host process monitoring; restart the daemon to enable crash recovery.", "warning");
                Volatile.Write(ref _hostProcessMonitoringActive, 0);
                Volatile.Write(ref _crashRestartTargetActive, 0);
                return;
            }
            if (response.Error is { } error) throw new RenderRpcException(error);
            Volatile.Write(ref _hostProcessMonitoringActive, processId > 0 ? 1 : 0);
            if (processId == 0 || projectIdentifier is not null)
                SetCrashRestartTargetActive(!string.IsNullOrWhiteSpace(projectIdentifier));
        }
        catch
        {
            Volatile.Write(ref _hostProcessMonitoringActive, 0);
            Volatile.Write(ref _crashRestartTargetActive, 0);
            throw;
        }
    }

    private static void Spawn(int? hostProcessId)
    {
#if WINDOWS
        if (WinUI.App.IsPackaged())
        {
            try
            {
                var arguments = $"daemon --dataRoot=\"{MauiProgram.BasicDataPath}\" --userDataRoot=\"{MauiProgram.DataPath}\"";
                if (hostProcessId is > 0) arguments += $" --hostPid={hostProcessId.Value}";
                int result = ActivateApplication($"{WinUI.App.GetPackageFamilyName()}!Daemon", arguments);
                if (result < 0) System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(result);
                Logger.Log("Activated the local daemon through its application identity.");
                return;
            }
            catch (Exception ex) { Logger.Log(ex, "Activate local daemon by AUMID"); }
        }
#endif
        var executable = CliProcessLauncher.GetExecutableCandidates("daemon").FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Cannot locate the local daemon apphost.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        info.ArgumentList.Add("daemon");
        info.ArgumentList.Add($"--dataRoot={MauiProgram.BasicDataPath}");
        info.ArgumentList.Add($"--userDataRoot={MauiProgram.DataPath}");
        if (hostProcessId is > 0) info.ArgumentList.Add($"--hostPid={hostProcessId.Value}");
#if WINDOWS
        info.ArgumentList.Add("--forceRouteToCLI");
#endif
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the local daemon.");
        Logger.Log($"Started local daemon process {process.Id}.");
    }

#if WINDOWS
    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [System.Runtime.InteropServices.PreserveSig]
        int ActivateApplication(
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string appUserModelId,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string arguments,
            uint options, out uint processId);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager;

    internal static int ActivateApplication(string appUserModelId, string arguments)
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        return manager.ActivateApplication(appUserModelId, arguments, 0, out _);
    }
#endif

    private static async Task<bool> PingAsync(DaemonServerConnection connection, CancellationToken ct, int timeoutSeconds = 5)
    {
        try
        {
            await using var transport = connection.Connect("projects", $"daemon-ping-{Guid.NewGuid():N}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var response = await transport.SendAsync(new RenderRequestEnvelope
            {
                OperationCode = (int)DaemonOperation.GetServerInfo,
                Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
            }, timeout.Token).ConfigureAwait(false);
            if (response.Error is not null) return false;
            var info = RenderRpcSerializer.Deserialize<DaemonServerInfo>(response.Payload);
            return info.ProtocolVersion == DaemonDescriptor.CurrentProtocolVersion;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Logger.Log(ex, "Ping local daemon");
            return false;
        }
    }
}
