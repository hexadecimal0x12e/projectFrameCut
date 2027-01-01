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
        string? projectIdentifier = null, bool crashRestartEnabled = true)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is not null && await PingAsync(_connection, ct).ConfigureAwait(false))
            {
                if (hostProcessId.HasValue) await RegisterHostProcessAsync(_connection, hostProcessId.Value, projectIdentifier, crashRestartEnabled, ct).ConfigureAwait(false);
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
                    if (hostProcessId.HasValue) await RegisterHostProcessAsync(existing, hostProcessId.Value, projectIdentifier, crashRestartEnabled, ct).ConfigureAwait(false);
                    return existing;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
                descriptor = await DaemonDescriptor.ReadAsync(root, ct).ConfigureAwait(false);
            }

            var connection = await SpawnAsync(hostProcessId, ct).ConfigureAwait(false);
            _connection = connection;
            if (hostProcessId.HasValue) await RegisterHostProcessAsync(connection, hostProcessId.Value, projectIdentifier, crashRestartEnabled, ct).ConfigureAwait(false);
            return connection;
        }
        finally { Gate.Release(); }
    }

    private static async Task<DaemonServerConnection> SpawnAsync(int? hostProcessId, CancellationToken ct)
    {
        await Task.Run(() => Spawn(hostProcessId), ct).ConfigureAwait(false);
        var root = MauiProgram.BasicDataPath;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var descriptor = await DaemonDescriptor.ReadAsync(root, timeout.Token).ConfigureAwait(false);
                if (descriptor is not null)
                {
                    var connection = new DaemonServerConnection(descriptor);
                    if (await PingAsync(connection, timeout.Token).ConfigureAwait(false)) return connection;
                }
                await Task.Delay(150, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Logger.Log("The local daemon did not start within 30 seconds.", "error");
            throw new TimeoutException("The local daemon did not start within 30 seconds.");
        }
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

    private static async Task RegisterHostProcessAsync(DaemonServerConnection connection, int processId, string? projectIdentifier,
        bool crashRestartEnabled, CancellationToken ct)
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
                    CrashRestartDisabled = !crashRestartEnabled,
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
            Volatile.Write(ref _hostProcessMonitoringActive, processId > 0 && crashRestartEnabled ? 1 : 0);
            if (processId == 0 || !crashRestartEnabled || projectIdentifier is not null)
                SetCrashRestartTargetActive(crashRestartEnabled && !string.IsNullOrWhiteSpace(projectIdentifier));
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
        var executable = CliProcessLauncher.GetExecutableCandidates("daemon").FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Cannot locate the local daemon apphost.");
        List<string> arguments =
        [
            "daemon",
            $"--dataRoot={MauiProgram.BasicDataPath}",
            $"--userDataRoot={MauiProgram.DataPath}",
        ];
        if (hostProcessId is > 0) arguments.Add($"--hostPid={hostProcessId.Value}");
#if WINDOWS
        arguments.Add("--forceRouteToCLI");
        var processId = SpawnDetachedWindowsProcess(executable, arguments);
        Logger.Log($"Started local daemon process {processId}.");
#else
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the local daemon.");
        Logger.Log($"Started local daemon process {process.Id}.");
#endif
    }

#if WINDOWS
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateNoWindow = 0x08000000;
    private const int ErrorAccessDenied = 5;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        System.Text.StringBuilder? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    private static int SpawnDetachedWindowsProcess(string executable, IReadOnlyList<string> arguments)
    {
        var commandLine = BuildWindowsCommandLine(executable, arguments);
        var workingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable));
        var startupInfo = new StartupInfo
        {
            cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<StartupInfo>(),
        };

        // Avoid inheriting handles or staying inside the parent/debugger job object.
        var flags = CreateNoWindow | CreateNewProcessGroup | CreateBreakawayFromJob;
        var commandLineBuffer = new System.Text.StringBuilder(commandLine);
        var created = CreateProcessW(
            executable,
            commandLineBuffer,
            0,
            0,
            bInheritHandles: false,
            flags,
            0,
            workingDirectory,
            ref startupInfo,
            out var processInfo);

        if (!created)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (error == ErrorAccessDenied)
            {
                Logger.Log("Parent job object disallowed CREATE_BREAKAWAY_FROM_JOB when starting local daemon; retrying without breakaway.", "warning");
                commandLineBuffer = new System.Text.StringBuilder(commandLine);
                created = CreateProcessW(
                    executable,
                    commandLineBuffer,
                    0,
                    0,
                    bInheritHandles: false,
                    CreateNoWindow | CreateNewProcessGroup,
                    0,
                    workingDirectory,
                    ref startupInfo,
                    out processInfo);
                if (!created)
                {
                    error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                }
            }

            if (!created)
            {
                throw new System.ComponentModel.Win32Exception(error, "Cannot start the local daemon.");
            }
        }

        if (processInfo.hThread != 0) CloseHandle(processInfo.hThread);
        if (processInfo.hProcess != 0) CloseHandle(processInfo.hProcess);
        return unchecked((int)processInfo.dwProcessId);
    }

    private static string BuildWindowsCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var builder = new System.Text.StringBuilder();
        AppendWindowsArgument(builder, executable);
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            AppendWindowsArgument(builder, argument);
        }
        return builder.ToString();
    }

    private static void AppendWindowsArgument(System.Text.StringBuilder builder, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var backslashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }
            if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(ch);
            }
            backslashes = 0;
        }
        builder.Append('\\', backslashes * 2);
        builder.Append('"');
    }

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
