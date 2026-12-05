using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace projectFrameCut.Platforms.Android;

internal sealed class AndroidPluginIsolationPlatform(AndroidWorkerConnection host, PluginPackageManifest manifest) : IPluginIsolationPlatform
{
    public async ValueTask<IPluginIsolationSession> StartAsync(PluginIsolationLaunchContext context, CancellationToken cancellationToken = default)
    {
        if (context.Transport.ControlMode is not (IsolationControlMode.Auto or IsolationControlMode.TcpSocket)
            || context.Transport.PayloadMode is not (null or IsolationPayloadKind.LocalFile))
            throw new NotSupportedException("Android plugin isolation uses a loopback socket and local file payloads.");
        var pluginRoot = Path.GetFullPath(context.PluginRoot);
        var sessionRoot = Path.GetFullPath(context.SessionRoot);
        var external = manifest.BackendKind == PluginBackendKind.External;
        if (!AndroidWorkerProtocol.IsPluginId(context.PluginId) || !AndroidWorkerProtocol.IsHash(context.AuthenticationToken)
            || context.InstancePackageName != (external ? ExternalPluginBackendPlatform.InstanceName : AndroidWorkerProtocol.InstanceName)
            || pluginRoot != Path.Combine(Path.GetFullPath(MauiProgram.BasicDataPath), "Plugins", context.PluginId)
            || Path.GetDirectoryName(sessionRoot) != host.SessionDirectory
            || !Guid.TryParseExact(Path.GetFileName(sessionRoot), "N", out var sessionId)
            || Directory.Exists(sessionRoot))
            throw new InvalidDataException("Invalid Android plugin isolation launch context.");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        Stream? stream = null;
        StreamIsolationControlChannel? channel = null;
        bool workerRequested = false;
        Directory.CreateDirectory(sessionRoot);
        try
        {
            var packageHash = await StagePluginAsync(pluginRoot, Path.Combine(sessionRoot, "package.zip"), cancellationToken).ConfigureAwait(false);
            listener.Start();
            workerRequested = true;
            var response = await host.SendAsync(new(AndroidWorkerOperation.Start, sessionId, context.PluginId, packageHash,
                context.AuthenticationToken, ((IPEndPoint)listener.LocalEndpoint).Port, Environment.ProcessId), cancellationToken).ConfigureAwait(false);
            if (response.ProcessId <= 0) throw new InvalidDataException("The Android worker service returned an invalid worker PID.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(context.Transport.RequestTimeout);
            try
            {
                stream = await AndroidWorkerProtocol.AcceptAsync(listener, Convert.FromHexString(context.AuthenticationToken), timeout.Token)
                    .ConfigureAwait(false);
                if (external)
                    await PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(stream, context, timeout.Token).ConfigureAwait(false);
                else
                    await PluginIsolationHostHandshake.AuthorizeRuntimeAsync(stream, context, timeout.Token).ConfigureAwait(false);
                channel = new StreamIsolationControlChannel(stream, IsolationControlMode.TcpSocket);
                var negotiation = await channel.SendAsync(new RenderRequestEnvelope
                {
                    ClientId = $"plugin-host-{Environment.ProcessId}",
                    Operation = RenderOperation.IsolationNegotiate,
                    Payload = RenderRpcSerializer.Serialize(new IsolationNegotiateRequest
                    {
                        AuthenticationToken = context.AuthenticationToken,
                        HostProcessId = Environment.ProcessId,
                        PreferredPayloadKind = IsolationPayloadKind.LocalFile,
                    }),
                }, timeout.Token).ConfigureAwait(false);
                negotiation.Error?.ThrowAsException();
                var capabilities = RenderRpcSerializer.Deserialize<IsolationChannelCapabilities>(negotiation.Payload);
                if (capabilities.ProtocolVersion != PluginIsolationProtocol.CurrentVersion)
                    throw new InvalidDataException("Plugin isolation protocol version mismatch.");

                var options = new PluginIsolationTransportOptions
                {
                    ControlMode = IsolationControlMode.TcpSocket,
                    PayloadMode = IsolationPayloadKind.LocalFile,
                    RequestTimeout = context.Transport.RequestTimeout,
                    MaximumInlineBytes = context.Transport.MaximumInlineBytes,
                    MaximumPayloadBytes = context.Transport.MaximumPayloadBytes,
                    TerminateOnRemoteError = context.Transport.TerminateOnRemoteError,
                };
                var payloads = new SessionPayloadExchange(sessionRoot, options.MaximumInlineBytes, options.MaximumPayloadBytes);
                var resources = new SessionResourceBroker(sessionRoot, options.MaximumPayloadBytes);
                var session = new PluginIsolationSession(context.PluginId, channel, payloads, resources, capabilities, options, StopAsync);
                _ = MonitorAsync(session);
                Log($"Android plugin worker {response.ProcessId} started for '{context.PluginId}'.");
                return session;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Android plugin worker {response.ProcessId} did not complete startup. See worker-host.log.");
            }
        }
        catch
        {
            try
            {
                if (channel is not null) await channel.DisposeAsync().ConfigureAwait(false);
                else if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            }
            finally { await StopAsync("Worker startup failed.").ConfigureAwait(false); }
            throw;
        }
        finally { listener.Stop(); }

        async ValueTask StopAsync(string reason)
        {
            try
            {
                if (workerRequested && host.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await host.SendAsync(new(AndroidWorkerOperation.Stop, sessionId), timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Log(ex, $"stop Android plugin worker for '{context.PluginId}'"); }
            finally
            {
                try { if (Directory.Exists(sessionRoot)) Directory.Delete(sessionRoot, recursive: true); }
                catch (Exception ex) { Log(ex, "remove Android plugin worker session files"); }
            }
            Log($"Android plugin worker for '{context.PluginId}' stopped. {reason}");
        }

        async Task MonitorAsync(PluginIsolationSession session)
        {
            try
            {
                await Task.WhenAny(session.Control.Completion, host.Completion).ConfigureAwait(false);
                await session.TerminateAsync("The Android plugin worker connection closed. Reload the plugin to reconnect.").ConfigureAwait(false);
            }
            catch (Exception ex) { Log(ex, $"monitor Android plugin worker for '{context.PluginId}'"); }
        }
    }

    private async Task<string> StagePluginAsync(string pluginRoot, string archivePath, CancellationToken cancellationToken)
    {
        IEnumerable<PluginManifestFile> files = manifest.Files;
#if DEBUG
        if (manifest.Files.Count == 0 && PluginPackageSecurityService.IsPluginTrustDisabled)
            files = Directory.EnumerateFiles(pluginRoot, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).Select(path => new PluginManifestFile { Path = Path.GetRelativePath(pluginRoot, path) });
#endif
        await using (var output = File.Create(archivePath))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var path = PluginTrustValidator.NormalizeManifestPath(file.Path);
                await using var source = File.OpenRead(Path.Combine(pluginRoot, path));
                await using var entry = archive.CreateEntry(path, CompressionLevel.Fastest).Open();
                using var hash = SHA256.Create();
                await using var hashing = new CryptoStream(source, hash, CryptoStreamMode.Read, leaveOpen: true);
                await hashing.CopyToAsync(entry, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(file.Sha256) &&
                    !string.Equals(Convert.ToHexString(hash.Hash!), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException($"The installed plugin file '{path}' changed after verification.");
            }
        }
        await using var package = File.OpenRead(archivePath);
        return Convert.ToHexString(await SHA256.HashDataAsync(package, cancellationToken).ConfigureAwait(false));
    }
}
