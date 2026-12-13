#if !HEADLESS
using System.Diagnostics;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;

namespace projectFrameCut.PowerShell;

/// <summary>Status of the local background project daemon.</summary>
public sealed class ProjectDaemonInfo
{
    public bool IsRunning { get; init; }
    public Guid ServerId { get; init; }
    public string DisplayName { get; init; } = "";
    public int ProtocolVersion { get; init; }
    public int SessionCount { get; init; }
    public int ProcessId { get; init; }
    public DateTime? StartedAtUtc { get; init; }
    public bool SupportsLocalProjectPaths { get; init; }
}

internal static class DaemonConnector
{
    internal static RemoteProjectServer Discover(string executable, CancellationToken cancellationToken)
    {
        string appRoot = ResolveRoot(executable, "app_data_root", cancellationToken);
        string userRoot = ResolveRoot(executable, "user_data_root", cancellationToken);
        string descriptorPath = DaemonDescriptor.GetPath(appRoot);
        DaemonDescriptor? descriptor = Read(descriptorPath);
        if (descriptor is not null && Probe(descriptor, cancellationToken) is not null)
            return CreateServer(descriptor);

        string daemonExecutable;
        string? aumid;
        try
        {
            daemonExecutable = ResolveRoot(executable, "daemon_path", cancellationToken);
            if (!File.Exists(daemonExecutable)) daemonExecutable = executable;
            try { aumid = ResolveRoot(executable, "daemon_aumid", cancellationToken); }
            catch (Exception) { aumid = null; }
        }
        catch (Exception) { daemonExecutable = executable; aumid = null; }
        var arguments = $"daemon --dataRoot=\"{appRoot}\" --userDataRoot=\"{userRoot}\"";
#if WINDOWS
        if (!string.IsNullOrWhiteSpace(aumid))
        {
            try
            {
                var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                int result = manager.ActivateApplication(aumid, arguments, 0, out _);
                if (result < 0) System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(result);
            }
            catch (Exception) { aumid = null; }
        }
#endif
        if (string.IsNullOrWhiteSpace(aumid))
        {
            var start = new ProcessStartInfo(daemonExecutable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("daemon");
            start.ArgumentList.Add($"--dataRoot={appRoot}");
            start.ArgumentList.Add($"--userDataRoot={userRoot}");
#if WINDOWS
            start.ArgumentList.Add("--forceRouteToCLI");
#endif
            using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start '{executable}'.");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            descriptor = Read(descriptorPath);
            if (descriptor is not null && Probe(descriptor, timeout.Token) is not null)
                return CreateServer(descriptor);
            Thread.Sleep(150);
        }
    }

    internal static ProjectDaemonInfo GetStatus(string executable, CancellationToken cancellationToken)
    {
        string appRoot = ResolveRoot(executable, "app_data_root", cancellationToken);
        return Describe(Read(DaemonDescriptor.GetPath(appRoot)), cancellationToken);
    }

    internal static ProjectDaemonInfo Start(string executable, CancellationToken cancellationToken)
    {
        RemoteProjectServer server = Discover(executable, cancellationToken);
        return Describe(server.Daemon, cancellationToken);
    }

    internal static bool Shutdown(string executable, int timeoutSeconds, CancellationToken cancellationToken)
    {
        string appRoot = ResolveRoot(executable, "app_data_root", cancellationToken);
        DaemonDescriptor? descriptor = Read(DaemonDescriptor.GetPath(appRoot));
        if (descriptor is null || !IsAlive(descriptor.ProcessId)) return false;

        IRenderTransport? transport = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            transport = CreateTransport(descriptor);
            transport.SendAsync(new RenderRequestEnvelope
            {
                OperationCode = (int)DaemonOperation.Shutdown,
                Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
            }, timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception) { }
        finally
        {
            if (transport is not null)
                try { transport.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }

        try
        {
            using var process = Process.GetProcessById(descriptor.ProcessId);
            return process.WaitForExit(checked((timeoutSeconds + 5) * 1000)) || process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }
    }

    private static ProjectDaemonInfo Describe(DaemonDescriptor? descriptor, CancellationToken cancellationToken)
    {
        if (descriptor is null) return new ProjectDaemonInfo();
        DaemonServerInfo? info = Probe(descriptor, cancellationToken);
        return new ProjectDaemonInfo
        {
            IsRunning = info is not null,
            ServerId = info?.ServerId ?? descriptor.ServerId,
            DisplayName = info?.DisplayName ?? descriptor.DisplayName,
            ProtocolVersion = info?.ProtocolVersion ?? descriptor.ProtocolVersion,
            SessionCount = info?.SessionCount ?? 0,
            ProcessId = descriptor.ProcessId,
            StartedAtUtc = descriptor.StartedAtUtc,
            SupportsLocalProjectPaths = info?.SupportsLocalProjectPaths ?? false,
        };
    }

    private static DaemonServerInfo? Probe(DaemonDescriptor descriptor, CancellationToken cancellationToken)
    {
        IRenderTransport? transport = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            transport = CreateTransport(descriptor);
            var response = transport.SendAsync(new RenderRequestEnvelope
            {
                OperationCode = (int)DaemonOperation.GetServerInfo,
                Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
            }, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (response.Error is not null || response.Payload.Length == 0) return null;
            DaemonServerInfo info = RenderRpcSerializer.Deserialize<DaemonServerInfo>(response.Payload);
            return info.ProtocolVersion == DaemonDescriptor.CurrentProtocolVersion ? info : null;
        }
        catch (Exception) { return null; }
        finally
        {
            if (transport is not null)
                try { transport.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }
    }

    private static RemoteProjectServer CreateServer(DaemonDescriptor descriptor) => new(new Uri("daemon://local/"),
        descriptor.Token, new RemoteServerManifest(descriptor.ServerId, descriptor.DisplayName, []), descriptor);

    private static IRenderTransport CreateTransport(DaemonDescriptor descriptor) => descriptor.IsUnixSocket
        ? new UnixSocketRenderClientTransport(descriptor.SocketPath, descriptor.Token, $"daemon-powershell-{Guid.NewGuid():N}")
        : new NamedPipeRenderClientTransport(descriptor.PipeName, descriptor.Token, $"daemon-powershell-{Guid.NewGuid():N}");

    private static bool IsAlive(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static DaemonDescriptor? Read(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<DaemonDescriptor>(File.ReadAllText(path))
                : null;
        }
        catch (Exception) { return null; }
    }

    private static string ResolveRoot(string executable, string command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(command);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start '{executable}'.");
        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
        });
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
        string output = outputTask.GetAwaiter().GetResult().Trim();
        string error = errorTask.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Failed to resolve the daemon data root ({process.ExitCode}): {error}");
        string path = (string.IsNullOrWhiteSpace(error) ? output : error)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
            ?? throw new InvalidOperationException("projectFrameCut returned an empty daemon data root.");
        if (command == "daemon_aumid") return path.Trim();
        return Path.GetFullPath(path);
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
#endif
}
#endif
