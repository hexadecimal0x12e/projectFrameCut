using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;

namespace projectFrameCut.Render.PluginIsolation;

public sealed class ExternalPluginBackendContext
{
    public required string PluginId { get; init; }
    public required string PluginRoot { get; init; }
    public required string Locale { get; init; }
    public required IReadOnlyDictionary<string, string> Configuration { get; init; }
}

public static class ExternalPluginBackend
{
    public static Task RunAsync(
        string[] args,
        Func<ExternalPluginBackendContext, IPluginBase> factory,
        CancellationToken cancellationToken = default) => RunAsync(args, factory, cancellationToken, null, null);

    internal static async Task RunAsync(string[] args, Func<ExternalPluginBackendContext, IPluginBase> factory,
        CancellationToken cancellationToken, int? androidPort, string? pluginDataRoot)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(factory);
        var options = RuntimeOptions.Parse(args, requirePipe: androidPort is null);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        var parentMonitor = androidPort is null ? MonitorParentAsync(options.ParentProcessId, lifetime) : null;
        try
        {
            if (androidPort is int port)
            {
                await using var stream = await AndroidWorkerProtocol.ConnectAsync(port, Convert.FromHexString(options.AuthenticationToken),
                    connectTimeout.Token).ConfigureAwait(false);
                try { await RunOnStreamAsync(stream, options, factory, lifetime, connectTimeout.Token, pluginDataRoot).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
                return;
            }

            await using var pipe = new NamedPipeClientStream(".", options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            Logger.Log($"External plugin backend connecting to '{options.PipeName}' for '{options.PluginId}'.");
            await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            await RunOnStreamAsync(pipe, options, factory, lifetime, connectTimeout.Token).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            if (parentMonitor is not null) await parentMonitor.ConfigureAwait(false);
        }
    }

    private static async Task RunOnStreamAsync(Stream stream, RuntimeOptions options,
        Func<ExternalPluginBackendContext, IPluginBase> factory, CancellationTokenSource lifetime,
        CancellationToken startupToken, string? pluginDataRoot = null)
    {
        var challenge = RandomNumberGenerator.GetBytes(32);
        var authorizationRequest = new RenderRequestEnvelope
        {
            ClientId = $"external-plugin-backend-{Environment.ProcessId}",
            Operation = RenderOperation.IsolationAuthorizeExternalBackend,
            Payload = RenderRpcSerializer.Serialize(new IsolationExternalBackendAuthorizationRequest
            {
                AuthenticationToken = options.AuthenticationToken,
                PluginId = options.PluginId,
                InstancePackageName = options.InstancePackageName,
                Challenge = challenge,
            }),
        };
        await IsolationFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(authorizationRequest), startupToken).ConfigureAwait(false);
        var responseData = await IsolationFrame.ReadAsync(stream, startupToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The host disconnected during external backend authorization.");
        var response = RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(responseData);
        response.Error?.ThrowAsException();
        if (response.RequestId != authorizationRequest.RequestId || response.ProtocolVersion != RenderProtocol.CurrentVersion)
            throw new InvalidDataException("The host returned an invalid external backend authorization envelope.");
        var authorization = RenderRpcSerializer.Deserialize<IsolationExternalBackendAuthorizationResponse>(response.Payload);
        if (!string.Equals(authorization.PluginId, options.PluginId, StringComparison.Ordinal) ||
            authorization.Challenge.Length != challenge.Length ||
            !CryptographicOperations.FixedTimeEquals(authorization.Challenge, challenge))
            throw new UnauthorizedAccessException("The host returned an invalid external backend authorization response.");

        if (pluginDataRoot is not null) GlobalPluginHelper.PluginsDataRootPath = pluginDataRoot;
        await using var payloads = new SessionPayloadExchange(options.SessionRoot);
        await using var resources = new SessionResourceBroker(options.SessionRoot);
        await using var communication = new NamedPipePluginCommunicationService(options.PluginId, lifetime.Token);
        using var communicationScope = GlobalPluginHelper.BeginPluginCommunicationScope(communication);
        using var service = new PluginIsolationWorkerService(
            options.AuthenticationToken,
            options.ParentProcessId,
            options.SessionRoot,
            options.PluginId,
            options.PluginRoot,
            string.Empty,
            payloads,
            resources,
            communication,
            lifetime,
            request => factory(new ExternalPluginBackendContext
            {
                PluginId = request.PluginId,
                PluginRoot = options.PluginRoot,
                Locale = request.Locale,
                Configuration = request.Configuration,
            }), runtimePlatform: pluginDataRoot is null ? null : "android");
        await StreamIsolationRequestDispatcher.RunAsync(stream, service, lifetime.Token).ConfigureAwait(false);
    }

    private static async Task MonitorParentAsync(int parentProcessId, CancellationTokenSource lifetime)
    {
        try
        {
            using var parent = Process.GetProcessById(parentProcessId);
            await parent.WaitForExitAsync(lifetime.Token).ConfigureAwait(false);
            if (!lifetime.IsCancellationRequested) lifetime.Cancel();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Log(ex, "monitor the external plugin backend host process", typeof(ExternalPluginBackend));
        }
    }
}
