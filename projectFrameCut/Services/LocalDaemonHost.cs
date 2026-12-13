using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectManagementService;

namespace projectFrameCut.Services;

internal static class LocalDaemonHost
{
    public static async Task<int> RunAsync(string userDataRoot, string projectsRoot, string appDataRoot, int timeoutSeconds, string? allowed,
        string? ffmpegRoot, CancellationToken ct)
    {
        var basicRoot = MauiProgram.BasicDataPath;
        var directory = DaemonDescriptor.GetDirectory(basicRoot);
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var lockPath = Path.Combine(directory, "daemon.lock");
        FileStream lockFile;
        try { lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Logger.Log("Another local daemon instance is already running.");
            return 0;
        }

        await using (lockFile)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                lifetime.Cancel();
            };
            var descriptor = new DaemonDescriptor
            {
                ProtocolVersion = DaemonDescriptor.CurrentProtocolVersion,
                ServerId = Guid.NewGuid(),
                DisplayName = $"{MauiProgram.AssemblyName} local daemon - {Environment.MachineName}@{Environment.UserName}",
                PipeName = OperatingSystem.IsWindows() ? $"pjfc-daemon-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(basicRoot)))[..32].ToLowerInvariant()}" : string.Empty,
                SocketPath = OperatingSystem.IsWindows() ? string.Empty : Path.Combine(directory, "daemon.sock"),
                Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ProcessId = Environment.ProcessId,
                StartedAtUtc = DateTime.UtcNow,
            };
            await DaemonDescriptor.WriteAsync(basicRoot, descriptor, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await using var sessions = new ManagedProjectSessions(projectsRoot, timeoutSeconds,
                    (root, startRenderer, token) => projectFrameCutServer.StartAsync(root, startRenderer,
                        userDataRoot, appDataRoot, allowed, ffmpegRoot, token, allowLocalFiles: true),
                    message => Logger.Log(message), exposeLocalAccess: true);
                var dispatcher = new DaemonDispatcher(sessions, descriptor, lifetime.Cancel);
                Logger.Log($"Local daemon {descriptor.ServerId:D} started.");
                if (OperatingSystem.IsWindows())
                    await new NamedPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message))
                        .ListenConcurrentAsync(descriptor.PipeName, descriptor.Token, cancellationToken: lifetime.Token)
                        .ConfigureAwait(false);
                else
                    await new UnixSocketRenderServer(dispatcher).RunConcurrentAsync(descriptor.SocketPath,
                        descriptor.Token, lifetime.Token).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                DaemonDescriptor.Delete(basicRoot);
                Logger.Log("Local daemon stopped.");
            }
        }
    }

    public static async Task<int> ShutdownAsync(CancellationToken ct)
    {
        var descriptor = await DaemonDescriptor.ReadAsync(MauiProgram.BasicDataPath, ct).ConfigureAwait(false);
        if (descriptor is null)
        {
            Console.Error.WriteLine("No local daemon is running.");
            return 0;
        }
        await using IRenderTransport transport = descriptor.IsUnixSocket
            ? new UnixSocketRenderClientTransport(descriptor.SocketPath, descriptor.Token, $"daemon-shutdown-{Guid.NewGuid():N}")
            : new NamedPipeRenderClientTransport(descriptor.PipeName, descriptor.Token, $"daemon-shutdown-{Guid.NewGuid():N}");
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await transport.SendAsync(new RenderRequestEnvelope
                {
                    OperationCode = (int)DaemonOperation.Shutdown,
                    Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RenderPipeException or OperationCanceledException)
            {
                Logger.Log(ex, "Request local daemon shutdown");
            }
        }
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(descriptor.ProcessId);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (ArgumentException) { }
        return 0;
    }

    private sealed class DaemonDispatcher(ManagedProjectSessions sessions, DaemonDescriptor descriptor, Action shutdown) : IRpcDispatcher
    {
        public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        {
            try
            {
                switch ((DaemonOperation)request.OperationCode)
                {
                    case DaemonOperation.GetServerInfo:
                        return Reply(request, new DaemonServerInfo
                        {
                            ProtocolVersion = descriptor.ProtocolVersion,
                            ServerId = descriptor.ServerId,
                            DisplayName = descriptor.DisplayName,
                            SessionCount = sessions.SessionCount,
                            SupportsLocalProjectPaths = true,
                        });
                    case DaemonOperation.ProjectManagement:
                        var project = RenderRpcSerializer.Deserialize<DaemonProjectRequest>(request.Payload);
                        return Wrap(request, await sessions.DispatchAsync(new RenderRequestEnvelope
                        {
                            RequestId = request.RequestId,
                            ClientId = request.ClientId,
                            ConnectionId = request.ConnectionId,
                            ProtocolVersion = request.ProtocolVersion,
                            OperationCode = project.OperationCode,
                            Payload = project.Payload,
                        }, cancellationToken).ConfigureAwait(false));
                    case DaemonOperation.SessionRpc:
                        var session = RenderRpcSerializer.Deserialize<DaemonSessionRequest>(request.Payload);
                        var inner = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(session.Envelope);
                        inner.RequestId = request.RequestId;
                        inner.ClientId = request.ClientId;
                        inner.ConnectionId = request.ConnectionId;
                        if ((DaemonSessionChannel)session.Channel == DaemonSessionChannel.Control)
                            return Wrap(request, await sessions.DispatchSessionAsync(session.SessionId, session.Token, inner).ConfigureAwait(false));
                        using (var use = sessions.Acquire(session.SessionId, session.Token, out var code))
                        {
                            if (use is null) return Wrap(request, ManagedProjectSessions.RouteError(inner, code));
                            IRpcDispatcher? dispatcher = (DaemonSessionChannel)session.Channel switch
                            {
                                DaemonSessionChannel.Editing => use.Workers.Editing,
                                DaemonSessionChannel.Render => use.Workers.Rendering,
                                _ => null,
                            };
                            if (dispatcher is null) return Wrap(request, Error(inner, RenderErrorCode.Unsupported, "This project session has no rendering channel."));
                            if ((DaemonSessionChannel)session.Channel == DaemonSessionChannel.Editing
                                && inner.OperationCode == (int)EditingOperation.GetRenderProjectState)
                            {
                                var state = RenderRpcSerializer.Deserialize<RenderProjectStateRequest>(inner.Payload);
                                state.PreferLocalMedia = true;
                                inner.Payload = RenderRpcSerializer.Serialize(state);
                            }
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, use.CancellationToken);
                            return Wrap(request, await dispatcher.DispatchAsync(inner, linked.Token).ConfigureAwait(false));
                        }
                    case DaemonOperation.Shutdown:
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(200).ConfigureAwait(false);
                            shutdown();
                        });
                        return Reply(request, new EmptyResponse());
                    default:
                        return Error(request, RenderErrorCode.Unsupported, "Unsupported daemon operation.");
                }
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested) Logger.Log(ex, "Local daemon request failed");
                return Failure(request, ex);
            }
        }

        private static RenderResponseEnvelope Wrap(RenderRequestEnvelope request, RenderResponseEnvelope response) => new()
        {
            RequestId = request.RequestId,
            Payload = RenderRpcSerializer.Serialize(response),
        };
    }
}
