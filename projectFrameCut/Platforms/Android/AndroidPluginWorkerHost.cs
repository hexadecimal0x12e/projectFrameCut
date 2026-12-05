using Java.Interop;
using Microsoft.Maui.Storage;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Setting.SettingManager;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace projectFrameCut.Platforms.Android;

internal static class AndroidPluginWorkerHost
{
    internal const string AllowNonShellSetting = "Security_AndroidWorker_AllowNonShell";
    private static readonly object StartGate = new();
    private static Task<AndroidWorkerConnection>? _starting;
    private static AndroidWorkerConnection? _connection;
    private static AndroidWorkerEndpoint? _renderWorkerEndpoint;
    private static int _refreshRenderPlugins;
    private static Launch? _pending;
    private static string? WorkerDirectory => global::Android.App.Application.Context.GetExternalFilesDir(null)?.AbsolutePath is { } path
        ? Path.Combine(path, "PluginWorkers") : null;

    internal static bool IsSupported => RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64;
    // Keep non-shell launch consent in app-private storage.
    internal static bool AllowNonShell => Preferences.Default.Get(AllowNonShellSetting, true);
    internal static bool IsConnected => Volatile.Read(ref _connection) is { IsConnected: true };
    internal static bool WasConnected => Volatile.Read(ref _connection) is not null;
    internal static AndroidWorkerEndpoint? ConnectedEndpoint =>
        Volatile.Read(ref _connection) is { IsConnected: true } host ? host.Endpoint : null;

    internal static void SetRenderWorkerEndpoint(AndroidWorkerEndpoint endpoint)
    {
        lock (StartGate)
        {
            if (_renderWorkerEndpoint != endpoint) _renderWorkerEndpoint = endpoint;
            if (_connection is not { IsConnected: true }) Interlocked.Exchange(ref _refreshRenderPlugins, 1);
        }
    }

    internal static bool TakeRenderPluginRefresh() => Interlocked.Exchange(ref _refreshRenderPlugins, 0) != 0 && !IsConnected;

    internal static void ReleaseRenderWorkerEndpoint()
    {
        lock (StartGate)
        {
            _renderWorkerEndpoint = null;
            _starting = null;
            Interlocked.Exchange(ref _connection, null)?.Close();
            Interlocked.Exchange(ref _refreshRenderPlugins, 0);
        }
    }

    internal static Task SetAllowNonShellAsync(bool allow)
    {
        if (WorkerDirectory is { } root) SetAdbLaunchPolicy(root, allow);
        Preferences.Default.Set(AllowNonShellSetting, allow);
        Log($"Allow non-shell Android workers: {allow}.");
        return Task.CompletedTask;
    }

    internal static Task<AndroidWorkerConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (StartGate)
        {
            if (_connection is { IsConnected: true } host) return Task.FromResult(host);
            if (_starting is null || _starting.IsCompleted)
                _starting = Task.Run(() => ConnectCoreAsync(cancellationToken));
            return _starting.WaitAsync(cancellationToken);
        }
    }

    private static async Task<AndroidWorkerConnection> ConnectCoreAsync(CancellationToken cancellationToken)
    {
        if (MainApplication.IsRenderWorkerProcess)
        {
            var endpoint = Volatile.Read(ref _renderWorkerEndpoint) ?? throw new IOException(SettingsManager.SettingLocalizedResources.Plugin_AndroidWorker_Waiting);
            var delegated = await AndroidWorkerConnection.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            lock (StartGate)
            {
                if (ReferenceEquals(endpoint, _renderWorkerEndpoint))
                {
                    Volatile.Write(ref _connection, delegated);
                    return delegated;
                }
            }
            delegated.Close();
            throw new IOException("The Android render worker plugin endpoint changed during startup.");
        }

        var launch = _pending ??= await PrepareAsync(cancellationToken).ConfigureAwait(false);
        var connection = await ConnectIfReadyAsync(launch, cancellationToken).ConfigureAwait(false)
            ?? await AndroidWorkerLaunchPage.ShowAsync(async (method, showAdb, ct) =>
            {
                if (method == AndroidWorkerLaunchMethod.Adb) await showAdb(launch.Command).ConfigureAwait(false);
                return await StartAndConnectAsync(launch, method, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _connection, connection);
        _pending = null;
        TryDeleteFile(Path.Combine(launch.Root, "key"));
        return connection;
    }

    internal static async Task<(AndroidWorkerConnection Connection, Action Close)> StartProjectHostAsync(
        AndroidWorkerLaunchMethod method, Func<string, Task>? showAdb, CancellationToken cancellationToken)
    {
        var launch = await PrepareAsync(cancellationToken, projectOnly: true).ConfigureAwait(false);
        try
        {
            if (method == AndroidWorkerLaunchMethod.Adb)
                await showAdb!(launch.Command).ConfigureAwait(false);
            var connection = await StartAndConnectAsync(launch, method, cancellationToken).ConfigureAwait(false);
            TryDeleteFile(Path.Combine(launch.Root, "key"));
            return (connection, () =>
            {
                connection.Close();
                DeleteSessionDirectory(launch.Root);
            });
        }
        catch
        {
            DeleteSessionDirectory(launch.Root);
            throw;
        }
    }

    private static async Task<AndroidWorkerConnection> StartAndConnectAsync(Launch launch, AndroidWorkerLaunchMethod method,
        CancellationToken cancellationToken)
    {
        if (await ConnectIfReadyAsync(launch, cancellationToken).ConfigureAwait(false) is { } existing)
            return existing;

        var starting = Path.Combine(launch.Root, "starting");
        var error = Path.Combine(launch.Root, "error");
        if (!Directory.Exists(starting))
        {
            TryDeleteFile(error);
            await PrepareRuntimeAsync(launch.Abi, launch.Archive, launch.Hash, cancellationToken).ConfigureAwait(false);
            await PrepareAdbLaunchAsync(launch, cancellationToken).ConfigureAwait(false);
            if (method == AndroidWorkerLaunchMethod.Shizuku &&
                TryStartShizuku(launch.Root, launch.Hash, AllowNonShell) is { } failure && !Directory.Exists(starting))
                throw new IOException(failure);
        }

        var deadline = Environment.TickCount64 + 25_000;
        while (true)
        {
            if (await ConnectIfReadyAsync(launch, cancellationToken).ConfigureAwait(false) is { } connection) return connection;
            if (File.Exists(error))
                throw new IOException((await File.ReadAllTextAsync(error, cancellationToken).ConfigureAwait(false)).Trim());
            if (method != AndroidWorkerLaunchMethod.Adb && Environment.TickCount64 >= deadline)
                throw new TimeoutException(SettingsManager.SettingLocalizedResources.Plugin_AndroidWorker_Timeout);
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private static unsafe string? TryStartShizuku(string launchRoot, string runtimeHash, bool allowNonShell)
    {
        var context = global::Android.App.Application.Context;
        using var launcher = context.ClassLoader?.LoadClass("pjfc.worker.WorkerLauncher")
            ?? throw new IOException("The Shizuku worker launcher is unavailable.");
        var method = JniEnvironment.StaticMethods.GetStaticMethodID(launcher.PeerReference, "tryStart",
            "(Landroid/content/Context;Ljava/lang/String;Ljava/lang/String;Z)Ljava/lang/String;");

        using var root = new Java.Lang.String(launchRoot);
        using var hash = new Java.Lang.String(runtimeHash);
        JniArgumentValue* args = stackalloc JniArgumentValue[4]
        {
            new(context.PeerReference),
            new(root.PeerReference),
            new(hash.PeerReference),
            new(allowNonShell),
        };
        var result = JniEnvironment.StaticMethods.CallStaticObjectMethod(launcher.PeerReference, method, args);
        GC.KeepAlive(context);
        return JniEnvironment.Strings.ToString(ref result, JniObjectReferenceOptions.CopyAndDispose);
    }

    private static async Task<AndroidWorkerConnection?> ConnectIfReadyAsync(Launch launch, CancellationToken cancellationToken)
    {
        var ready = Path.Combine(launch.Root, "ready");
        if (!File.Exists(ready)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var text = await File.ReadAllTextAsync(ready, timeout.Token).ConfigureAwait(false);
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
                throw new InvalidDataException("The Android worker AppHost published an invalid port.");
            return await AndroidWorkerConnection.ConnectAsync(new(launch.Root, port, Convert.ToHexString(launch.Key)), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is IOException or SocketException or UnauthorizedAccessException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<Launch> PrepareAsync(CancellationToken cancellationToken, bool projectOnly = false)
    {
        var abi = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64-v8a",
            Architecture.X64 => "x86_64",
            _ => throw new PlatformNotSupportedException("The Android plugin worker requires arm64 or x64."),
        };
        var app = global::Android.App.Application.Context;
        var root = WorkerDirectory
            ?? throw new IOException("The Android application external files directory is unavailable.");
        var assets = app.Assets ?? throw new IOException("The Android worker assets are unavailable.");
        using var hashReader = new StreamReader(assets.Open($"pjfc-workers/{abi}.zip.sha256"));
        var hash = (await hashReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim().ToLowerInvariant();
        if (!AndroidWorkerProtocol.IsHash(hash)) throw new InvalidDataException("Invalid Android worker package checksum.");

        var archive = Path.Combine(root, "runtimes", hash + ".zip");
        await PrepareRuntimeAsync(abi, archive, hash, cancellationToken).ConfigureAwait(false);
        var launches = Path.Combine(root, "launches");
        Directory.CreateDirectory(launches);
        foreach (var previous in Directory.EnumerateDirectories(launches))
        {
            if (Guid.TryParseExact(Path.GetFileName(previous), "N", out _) &&
                Directory.GetLastWriteTimeUtc(previous) < DateTime.UtcNow.AddDays(-1) &&
                !Directory.Exists(Path.Combine(previous, "starting")))
                DeleteSessionDirectory(previous);
        }
        var launchRoot = Path.Combine(launches, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(launchRoot, "sessions"));
        var key = RandomNumberGenerator.GetBytes(AndroidWorkerProtocol.KeySize);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(launchRoot, "key"), key, cancellationToken).ConfigureAwait(false);
            var script = Path.Combine(projectOnly ? launchRoot : root, "start.sh");
            var launch = new Launch(launchRoot, abi, archive, hash, AndroidWorkerProtocol.ServiceKey(key, hash), script);
            await PrepareAdbLaunchAsync(launch, cancellationToken).ConfigureAwait(false);
            return launch;
        }
        catch
        {
            DeleteSessionDirectory(launchRoot);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static async Task PrepareRuntimeAsync(string abi, string archive, string hash, CancellationToken cancellationToken)
    {
        if (File.Exists(archive) && await HasHashAsync(archive, hash, cancellationToken).ConfigureAwait(false)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        var temp = $"{archive}.{Guid.NewGuid():N}.tmp";
        try
        {
            var assets = global::Android.App.Application.Context.Assets
                ?? throw new IOException("The Android worker assets are unavailable.");
            await using (var input = assets.Open($"pjfc-workers/{abi}.zip"))
            await using (var output = File.Create(temp))
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            if (!await HasHashAsync(temp, hash, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The APK worker archive did not match its checksum.");
            File.Move(temp, archive, overwrite: true);
        }
        finally { TryDeleteFile(temp); }
    }

    private static async Task PrepareAdbLaunchAsync(Launch launch, CancellationToken cancellationToken)
    {
        var root = Path.GetDirectoryName(launch.Script)!;
        var config = Path.Combine(root, "launch.conf");
        var suffix = $".{Guid.NewGuid():N}.tmp";
        var scriptTemp = launch.Script + suffix;
        var configTemp = config + suffix;
        try
        {
            var app = global::Android.App.Application.Context;
            var assets = app.Assets ?? throw new IOException("The Android worker assets are unavailable.");
            var nativeDirectory = app.ApplicationInfo?.NativeLibraryDir ?? throw new IOException("The Android native library directory is unavailable.");
            await using (var input = assets.Open("pjfc-workers/start.sh"))
            await using (var output = File.Create(scriptTemp))
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(configTemp, $"{launch.Root}\n{launch.Hash}\n{nativeDirectory}\n", cancellationToken).ConfigureAwait(false);
            SetAdbLaunchPolicy(root, AllowNonShell);
            File.Move(scriptTemp, launch.Script, overwrite: true);
            File.Move(configTemp, config, overwrite: true);
        }
        finally
        {
            TryDeleteFile(scriptTemp);
            TryDeleteFile(configTemp);
        }
    }

    private static void SetAdbLaunchPolicy(string root, bool allowNonShell)
    {
        var marker = Path.Combine(root, "allow-non-shell");
        if (allowNonShell)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(marker, string.Empty);
        }
        else if (Directory.Exists(root)) File.Delete(marker);
    }

    private static string GetAdbCommand(string path, string launch)
    {
        const string primaryStorage = "/storage/emulated/0/";
        if (path.StartsWith(primaryStorage, StringComparison.Ordinal))
            path = "/sdcard/" + path[primaryStorage.Length..];
        if (path.Concat(launch).Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or '+' or '=' or '~')))
            throw new IOException("The Android worker path contains characters unsupported by the ADB launch command.");
        return path;
    }

    private static async Task<bool> HasHashAsync(string file, string hash, CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(file);
        return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false)),
            hash, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Log(ex, "remove an Android worker deployment file"); }
    }

    internal static void DeleteSessionDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) { Log(ex, "remove Android worker session files"); }
    }

    private sealed record Launch(string Root, string Abi, string Archive, string Hash, byte[] Key, string Script)
    {
        internal string Command { get; } = GetAdbCommand(Script, Root);
    }
}
