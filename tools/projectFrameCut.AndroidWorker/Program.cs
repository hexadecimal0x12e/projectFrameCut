using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using FFmpeg.AutoGen;
using FFmpeg.AutoGen.Native;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace projectFrameCut.AndroidWorker;

internal static class Program
{
    private static readonly JsonSerializerOptions PluginMetadataOptions = new() { PropertyNameCaseInsensitive = true };

    private static async Task<int> Main(string[] args)
    {
        MyLoggerExtensions.OnLog += (message, level) =>
        {
            if (level is "error" or "warn" or "warning" || (args is ["serve", ..] && level == "info"))
                Console.Error.WriteLine($"[{level}] {message}");
        };

        try
        {
            switch (args)
            {
                case ["serve", var launchRoot, var runtimeHash] when AndroidWorkerProtocol.IsHash(runtimeHash):
                    await ServeAsync(launchRoot, runtimeHash).ConfigureAwait(false);
                    return 0;
                case ["project", var role] when Enum.TryParse<AndroidWorkerRole>(role, out var workerRole)
                    && workerRole is AndroidWorkerRole.Editing or AndroidWorkerRole.Rendering or AndroidWorkerRole.Export:
                    return await RunProjectAsync(workerRole).ConfigureAwait(false);
                case ["plugin_worker" or "external_plugin_backend", ..]:
                    return await RunPluginAsync(args).ConfigureAwait(false);
                default:
                    throw new ArgumentException("Invalid Android worker AppHost arguments.");
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Android plugin worker AppHost");
            return 1;
        }
    }

    private static async Task ServeAsync(string launchRoot, string runtimeHash)
    {
        launchRoot = Path.GetFullPath(launchRoot);
        var launchKey = File.ReadAllBytes(Path.Combine(launchRoot, "key"));
        if (launchKey.Length != AndroidWorkerProtocol.KeySize) throw new InvalidDataException("Invalid Android worker launch key.");
        var key = AndroidWorkerProtocol.ServiceKey(launchKey, runtimeHash);
        CryptographicOperations.ZeroMemory(launchKey);
        var readyPath = Path.Combine(launchRoot, "ready");
        using var lifetime = new CancellationTokenSource();
        List<Task> owners = [];
        Task<NetworkStream>? acceptingOwner = null;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var endpoint = new AndroidWorkerEndpoint(launchRoot, port, Convert.ToHexString(key));
            File.WriteAllText(readyPath + ".tmp", port.ToString(CultureInfo.InvariantCulture));
            File.Move(readyPath + ".tmp", readyPath, overwrite: true);
            using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            NetworkStream owner;
            try
            {
                var accepting = AndroidWorkerProtocol.AcceptAsync(listener, key, startup.Token);
                while (!accepting.IsCompleted)
                {
                    if (!Directory.Exists(launchRoot)) startup.Cancel();
                    await Task.WhenAny(accepting, Task.Delay(250)).ConfigureAwait(false);
                }
                owner = await accepting.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (startup.IsCancellationRequested)
            {
                return;
            }
            owners.Add(RunOwnerAsync(owner, endpoint, lifetime.Token));
            while (owners.Count > 0)
            {
                acceptingOwner ??= AndroidWorkerProtocol.AcceptAsync(listener, key, lifetime.Token);
                var completed = await Task.WhenAny(owners.Append(acceptingOwner)).ConfigureAwait(false);
                if (completed == acceptingOwner)
                {
                    owner = await acceptingOwner.ConfigureAwait(false);
                    acceptingOwner = null;
                    owners.Add(RunOwnerAsync(owner, endpoint, lifetime.Token));
                }
                else
                {
                    await completed.ConfigureAwait(false);
                    owners.Remove(completed);
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            listener.Stop();
            if (acceptingOwner is not null)
            {
                try { using var connection = await acceptingOwner.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
            }
            await Task.WhenAll(owners).ConfigureAwait(false);
            TryDeleteDirectory(Path.Combine(launchRoot, "sessions"));
        }
    }

    private static async Task RunOwnerAsync(NetworkStream stream, AndroidWorkerEndpoint endpoint, CancellationToken cancellationToken)
    {
        await using var owner = stream;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workers = new ConcurrentDictionary<Guid, Worker>();
        var requests = Channel.CreateBounded<AndroidWorkerRequest>(1);
        var reader = ReadRequestsAsync();
        try
        {
            await foreach (var request in requests.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                AndroidWorkerResponse response;
                try
                {
                    switch (request.Operation)
                    {
                        case AndroidWorkerOperation.Start:
                            if (workers.ContainsKey(request.SessionId))
                                throw new InvalidOperationException("This worker session is already running.");
                            var worker = await StartWorkerAsync(endpoint, request, lifetime.Token).ConfigureAwait(false);
                            workers[request.SessionId] = worker;
                            response = new(worker.Id);
                            _ = ReapWorkerAsync(request.SessionId, worker);
                            break;
                        case AndroidWorkerOperation.Stop:
                            if (workers.TryRemove(request.SessionId, out var stopped))
                                await stopped.StopAsync().ConfigureAwait(false);
                            response = new();
                            break;
                        default:
                            throw new InvalidDataException("Unknown Android worker operation.");
                    }
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    Log(ex, $"handle Android worker operation {request.Operation}");
                    response = new(Error: ex.Message);
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await AndroidWorkerProtocol.WriteAsync(owner, response, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex, "serve the Android worker connection"); }
        finally
        {
            lifetime.Cancel();
            await reader.ConfigureAwait(false);
            List<Task> stopping = [];
            foreach (var entry in workers)
                if (workers.TryRemove(entry)) stopping.Add(entry.Value.StopAsync());
            await Task.WhenAll(stopping).ConfigureAwait(false);
        }

        async Task ReadRequestsAsync()
        {
            try
            {
                while (await AndroidWorkerProtocol.ReadAsync<AndroidWorkerRequest>(owner, lifetime.Token).ConfigureAwait(false) is { } request)
                    if (!requests.Writer.TryWrite(request)) throw new InvalidDataException("Too many pending Android worker requests.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { Log(ex, "read requests from the Android plugin host"); }
            finally
            {
                lifetime.Cancel();
                requests.Writer.TryComplete();
            }
        }

        async Task ReapWorkerAsync(Guid sessionId, Worker worker)
        {
            try
            {
                await worker.Exit.ConfigureAwait(false);
                if (workers.TryRemove(new KeyValuePair<Guid, Worker>(sessionId, worker))) worker.Dispose();
            }
            catch (Exception ex) { Log(ex, $"observe Android plugin worker {worker.Id}"); }
        }
    }

    private static async Task<Worker> StartWorkerAsync(AndroidWorkerEndpoint endpoint, AndroidWorkerRequest request, CancellationToken cancellationToken)
    {
        if (request.Role is AndroidWorkerRole.Editing or AndroidWorkerRole.Rendering or AndroidWorkerRole.Export)
            return await StartProjectWorkerAsync(endpoint, request, cancellationToken).ConfigureAwait(false);
        if (request.Role != AndroidWorkerRole.Plugin)
            throw new InvalidDataException("Unknown Android worker role.");
        if (request is not { PluginId: { } pluginId, Token: { } token, PackageHash: { } packageHash, HostProcessId: > 0, Port: >= 1024 and <= 65535 }
            || request.SessionId == Guid.Empty || !AndroidWorkerProtocol.IsPluginId(pluginId)
            || !AndroidWorkerProtocol.IsHash(token) || !AndroidWorkerProtocol.IsHash(packageHash))
            throw new InvalidDataException("Invalid Android plugin worker launch request.");

        var sessionRoot = Path.Combine(endpoint.LaunchRoot, "sessions", request.SessionId.ToString("N"));
        var stage = Path.Combine(AppContext.BaseDirectory, request.SessionId.ToString("N"));
        if (!Directory.Exists(sessionRoot) || File.GetAttributes(sessionRoot).HasFlag(FileAttributes.ReparsePoint) || Directory.Exists(stage))
            throw new IOException("Invalid Android worker session directory.");
        Directory.CreateDirectory(stage);
        Worker? worker = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var archive = Path.Combine(stage, "package.zip");
            await using (var input = File.OpenRead(Path.Combine(sessionRoot, "package.zip")))
            await using (var output = File.Create(archive))
                await input.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
            await using (var input = File.OpenRead(archive))
            {
                var digest = Convert.ToHexString(await SHA256.HashDataAsync(input, timeout.Token).ConfigureAwait(false));
                if (!string.Equals(digest, packageHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The staged Android plugin package did not match its hash.");
            }
            var pluginRoot = Path.Combine(stage, "plugin");
            await ZipFile.ExtractToDirectoryAsync(archive, pluginRoot, timeout.Token).ConfigureAwait(false);
            File.Delete(archive);
            PluginMetadata? metadata;
            await using (var input = File.OpenRead(Path.Combine(pluginRoot, "metadata.json")))
                metadata = await JsonSerializer.DeserializeAsync<PluginMetadata>(input, PluginMetadataOptions, timeout.Token).ConfigureAwait(false);
            if (metadata is null || metadata.PluginID != pluginId)
                throw new InvalidDataException("The staged Android plugin metadata does not match the launch request.");
            var pluginAssembly = metadata.BackendKind == PluginBackendKind.External
                ? PluginTrustValidator.NormalizeAndroidBackendAssemblyPath(metadata.ExternalBackend?.AndroidAssembly
                    ?? throw new InvalidDataException("The staged package does not declare an Android assembly."))
                : null;
            if (!File.Exists(Path.Combine(pluginRoot, pluginAssembly ?? pluginId + ".dll.enc")))
                throw new FileNotFoundException("The staged Android plugin assembly is missing.");

            var dataRoot = Path.GetFullPath(Path.Combine(endpoint.LaunchRoot, "..", "..", "data"));
            Directory.CreateDirectory(Path.Combine(dataRoot, pluginId));
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("AppHost path is unavailable."))
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                WorkingDirectory = pluginRoot,
            };
            var instance = pluginAssembly is null ? AndroidWorkerProtocol.InstanceName : ExternalPluginBackendPlatform.GetInstanceName(request.HostProcessId);
            foreach (var arg in new[]
            {
                "plugin_worker", $"--pluginId={pluginId}", $"--pluginRoot={pluginRoot}", $"--sessionRoot={sessionRoot}",
                $"--parentPid={request.HostProcessId.ToString(CultureInfo.InvariantCulture)}", $"--instancePackageName={instance}",
                $"--{AndroidWorkerProtocol.PluginPortOption}={request.Port.ToString(CultureInfo.InvariantCulture)}",
                $"--{AndroidWorkerProtocol.PluginDataRootOption}={dataRoot}",
            })
                start.ArgumentList.Add(arg);
            if (pluginAssembly is not null) start.ArgumentList.Add($"--pluginAssembly={pluginAssembly}");
            var libraryPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
            start.Environment["LD_LIBRARY_PATH"] = $"{(string.IsNullOrEmpty(libraryPath) ? AppContext.BaseDirectory : libraryPath)}:{pluginRoot}";
            var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Android plugin worker.");
            worker = new Worker(process, stage, pluginId);
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            return worker;
        }
        catch
        {
            if (worker is not null) await worker.StopAsync().ConfigureAwait(false);
            else TryDeleteDirectory(stage);
            throw;
        }
    }

    private static async Task<Worker> StartProjectWorkerAsync(AndroidWorkerEndpoint endpoint, AndroidWorkerRequest request, CancellationToken cancellationToken)
    {
        if (request.SessionId == Guid.Empty || !AndroidWorkerProtocol.IsHash(request.PackageHash))
            throw new InvalidDataException("Invalid Android project worker request.");
        var session = Path.Combine(endpoint.LaunchRoot, "sessions", request.SessionId.ToString("N"));
        var configuration = Path.Combine(session, "request.json");
        if (new FileInfo(configuration).Length > 1024 * 1024)
            throw new InvalidDataException("Android project worker configuration is too large.");
        var json = await File.ReadAllBytesAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(json)), request.PackageHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Android project worker configuration hash mismatch.");
        var options = JsonSerializer.Deserialize<AndroidProjectWorkerOptions>(json);
        if (options is null || options.SessionRoot != session || !AndroidWorkerProtocol.IsHash(options.Token))
            throw new InvalidDataException("Invalid Android project worker configuration.");
        File.Delete(configuration);
        json = JsonSerializer.SerializeToUtf8Bytes(options with { PluginHost = endpoint });

        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("project");
        start.ArgumentList.Add(request.Role.ToString());
        var process = Process.Start(start) ?? throw new IOException("Could not start the Android project worker.");
        var worker = new Worker(process, null, request.Role.ToString(), session);
        try
        {
            await process.StandardInput.WriteLineAsync(Convert.ToBase64String(json).AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            return worker;
        }
        catch
        {
            await worker.StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<int> RunProjectAsync(AndroidWorkerRole role)
    {
        var input = await Console.In.ReadLineAsync().ConfigureAwait(false) ?? throw new EndOfStreamException("Missing worker configuration.");
        var options = JsonSerializer.Deserialize<AndroidProjectWorkerOptions>(Convert.FromBase64String(input))
            ?? throw new InvalidDataException("Missing Android project worker options.");
        MonitorSupervisor();
        InitializeFFmpeg();
        return await projectFrameCut.AndroidShellProjectRuntime.RunAsync(role, options).ConfigureAwait(false);
    }

    private static async Task<int> RunPluginAsync(string[] args)
    {
        if (CLIProgram.GetOption(args, AndroidWorkerProtocol.PluginPortOption, required: false) is not null)
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = await Console.In.ReadLineAsync(startup.Token).ConfigureAwait(false);
            if (token is null || !AndroidWorkerProtocol.IsHash(token)) throw new InvalidDataException("Invalid Android plugin worker token.");
            MonitorSupervisor();
            args = [.. args, $"--token={token}"];
        }
        InitializeFFmpeg();
        return CLIProgram.CLIMain(args);
    }

    private static void InitializeFFmpeg()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libavutil.so")))
        {
            if (AppContext.TryGetSwitch("projectFrameCut.AndroidBuiltInWorker", out var builtIn) && builtIn)
                throw new DllNotFoundException("The APK FFmpeg libraries are unavailable for this worker ABI.");
            return;
        }
        DynamicallyLoadedBindings.EnableAutoInitialization = false;
        DynamicallyLoadedBindings.ThrowErrorIfFunctionNotFound = true;
        DynamicallyLoadedBindings.FunctionResolver = new AndroidFunctionResolver();
        ffmpeg.RootPath = AppContext.BaseDirectory;
        DynamicallyLoadedBindings.LoadBinding();
    }

    private static void MonitorSupervisor() => _ = Task.Run(static () =>
    {
        try { Console.In.Read(); }
        catch (Exception ex) { Log(ex, "monitor Android worker supervisor pipe"); }
        Environment.Exit(1);
    });

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) { Log(ex, "clean up Android plugin worker files"); }
    }

    private sealed class Worker(Process process, string? stage, string pluginId, string? session = null)
    {
        internal int Id { get; } = process.Id;
        internal Task Exit { get; } = ObserveExitAsync(process, pluginId, session);

        private static async Task ObserveExitAsync(Process process, string pluginId, string? session)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0)
                Log($"Android plugin worker {process.Id} ('{pluginId}') exited with code {process.ExitCode}.", "warn");
            if (session is not null && Directory.Exists(session))
            {
                try { File.WriteAllText(Path.Combine(session, "exit"), process.ExitCode.ToString(CultureInfo.InvariantCulture)); }
                catch (Exception ex) { Log(ex, "record Android worker exit status"); }
            }
        }

        internal async Task StopAsync()
        {
            try
            {
                try { await Exit.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await Exit.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Log(ex, $"stop Android plugin worker '{pluginId}'"); }
            finally { Dispose(); }
        }

        internal void Dispose()
        {
            process.Dispose();
            if (stage is not null) TryDeleteDirectory(stage);
        }
    }
}
