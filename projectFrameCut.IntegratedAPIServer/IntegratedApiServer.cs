using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.IntegratedAPIServer.Headless;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using WatsonWebserver.Core;
using WatsonWebserver.Lite;
using WatsonHttpMethod = WatsonWebserver.Core.HttpMethod;

namespace projectFrameCut.IntegratedAPIServer;

public sealed class IntegratedApiServer : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private WebserverLite? _server;
    private byte[]? _rpcTokenHash;
    private HeadlessProjectService? _headlessService;
    private bool _ownsHeadlessService;
    private EditingServerHost? _editingHost;
    private EditingClient? _editingProjectClient;
    private EditingStateClient? _editingStateClient;
    private RenderBackendService? _ownedRenderService;
    private IRpcDispatcher? _editingDispatcher;

    public bool IsRunning => _server?.IsListening == true;

    public Uri? ListenUri { get; private set; }

    public Task StartAsync(IntegratedApiServerOptions options, CancellationToken cancellationToken = default)
        => StartCoreAsync(options, null, cancellationToken);

    public async Task StartHeadlessAsync(IntegratedApiServerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ProjectRoot)) throw new ArgumentException("Headless mode requires a project root.", nameof(options));
        if (string.IsNullOrEmpty(options.RpcToken)) throw new ArgumentException("Headless mode requires an RPC token.", nameof(options));
        await StartCoreAsync(options, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartHeadlessAsync(IntegratedApiServerOptions options, HeadlessProjectService headlessService, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(headlessService);
        if (string.IsNullOrEmpty(options.RpcToken)) throw new ArgumentException("Headless mode requires an RPC token.", nameof(options));
        await StartCoreAsync(options, headlessService, cancellationToken).ConfigureAwait(false);
    }

    private async Task StartCoreAsync(IntegratedApiServerOptions options, HeadlessProjectService? headlessServiceOverride, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateListenUri(options.ListenUri);
        if (!string.IsNullOrEmpty(options.RpcToken)) ValidateRpcToken(options.RpcToken);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_server is not null) throw new InvalidOperationException("The integrated API server is already running.");
            if (string.Equals(options.ListenUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !IsLoopbackHost(options.ListenUri.Host))
                options.WarningSink?.Invoke("The integrated API server is listening on an unencrypted LAN HTTP endpoint. Credentials and project data are not protected in transit.");

            bool hasRpc = !string.IsNullOrEmpty(options.RpcToken);
            _ownsHeadlessService = headlessServiceOverride is null && hasRpc;
            _rpcTokenHash = hasRpc ? SHA256.HashData(Encoding.UTF8.GetBytes(options.RpcToken!)) : null;

            if (hasRpc)
            {
                // Both endpoints are hosted by this process. Unless the caller
                // supplies a dispatcher (for example a proxy to the editing
                // worker), the editing backend runs in-process and owns the
                // project state consumed by the render backend.
                _editingDispatcher = options.EditingDispatcher;
                if (_editingDispatcher is null)
                {
                    _editingHost = new EditingServerHost(options.ProjectRoot, options.DataRoot,
                        projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance);
                    _editingDispatcher = _editingHost.GuiDispatcher;
                    _editingProjectClient = _editingHost.ConnectGui();
                }

                if (headlessServiceOverride is not null)
                {
                    _headlessService = headlessServiceOverride;
                    if (_editingHost is not null && !_headlessService.HasEditingState)
                    {
                        _editingStateClient = new EditingStateClient(_editingHost.ConnectRender("integrated-render"));
                        _headlessService.AttachEditingState(_editingStateClient);
                    }
                }
                else
                {
                    if (_editingHost is not null)
                        _editingStateClient = new EditingStateClient(_editingHost.ConnectRender("integrated-render"));
                    _ownedRenderService = new RenderBackendService(stateRoot: options.DataRoot, editing: _editingStateClient);
                    _headlessService = new HeadlessProjectService(_ownedRenderService, options.GlobalAssetsDatabasePath);
                }
            }

            if (_editingProjectClient is not null && !string.IsNullOrWhiteSpace(options.ProjectRoot))
                await _editingProjectClient.OpenProjectAsync(new OpenEditingProjectRequest { ProjectRoot = options.ProjectRoot }, cancellationToken).ConfigureAwait(false);

            if (_headlessService is not null && !_headlessService.IsInitialized && !string.IsNullOrWhiteSpace(options.ProjectRoot))
                await _headlessService.InitializeAsync(options.ProjectRoot, cancellationToken, projectFrameCut.Render.PluginIsolation.ProjectExternalSourceDatabase.ParseApprovals(options.ProjectRoot, options.AllowExternalSources)).ConfigureAwait(false);

            bool ssl = string.Equals(options.ListenUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var settings = new WebserverSettings(options.ListenUri.Host, options.ListenUri.Port, ssl);
            settings.IO.MaxRequestBodySize = RenderProtocol.MaxPipeFrameBytes;
            settings.IO.EnableKeepAlive = true;
            settings.Ssl.SslCertificate = options.SslCertificate;
            settings.Ssl.PfxCertificateFile = options.SslCertificateFile;
            settings.Ssl.PfxCertificatePassword = options.SslCertificatePassword;

            var server = new WebserverLite(settings, DispatchRequestAsync);
            try { await server.StartAsync(cancellationToken).ConfigureAwait(false); }
            catch { server.Dispose(); throw; }
            _server = server;
            ListenUri = options.ListenUri;
        }
        catch
        {
            _server?.Dispose();
            _server = null;
            ListenUri = null;
            await DisposeRuntimeAsync().ConfigureAwait(false);
            throw;
        }
        finally { _lifecycleLock.Release(); }
    }

    private async Task DispatchRequestAsync(HttpContextBase context)
    {
        try
        {
            string path = context.Request.Url.RawWithoutQuery.TrimEnd('/');
            if (path.Length == 0) path = "/";
            switch (context.Request.Method)
            {
                case WatsonHttpMethod.GET when path == "/health":
                    await SendJsonAsync(context, new HealthResponse("ok", true), IntegratedApiJsonContext.Default.HealthResponse).ConfigureAwait(false); return;
#if DEBUG
                case WatsonHttpMethod.GET when path == "/echo": await HandleEchoAsync(context).ConfigureAwait(false); return;
#endif
                case WatsonHttpMethod.POST when path == "/render/rpc": await HandleRenderRpcAsync(context).ConfigureAwait(false); return;
                case WatsonHttpMethod.POST when path == "/editing/rpc": await HandleEditingRpcAsync(context).ConfigureAwait(false); return;
                case WatsonHttpMethod.GET when path.StartsWith("/render/artifact/", StringComparison.Ordinal): await HandleArtifactAsync(context, path).ConfigureAwait(false); return;
                default: context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); return;
            }
        }
        catch (OperationCanceledException) when (context.Token.IsCancellationRequested) { return; }
        catch { if (!context.Response.ResponseSent) { context.Response.StatusCode = 500; await context.Response.Send(context.Token).ConfigureAwait(false); } }
    }

#if DEBUG
    private static async Task HandleEchoAsync(HttpContextBase context)
    {
        string message = context.Request.RetrieveQueryValue("message") ?? string.Empty;
        if (message.Length > 1024) { await SendTextAsync(context, "The echo message cannot exceed 1024 characters.", 400).ConfigureAwait(false); return; }
        await SendJsonAsync(context, new EchoResponse(message), IntegratedApiJsonContext.Default.EchoResponse).ConfigureAwait(false);
    }
#endif

    private Task HandleRenderRpcAsync(HttpContextBase context)
        => _headlessService is { } service ? HandleRpcAsync(context, service) : SendNotFoundAsync(context);

    private Task HandleEditingRpcAsync(HttpContextBase context)
        => _editingDispatcher is { } dispatcher ? HandleRpcAsync(context, dispatcher) : SendNotFoundAsync(context);

    private async Task HandleRpcAsync(HttpContextBase context, IRpcDispatcher dispatcher)
    {
        if (!ValidateBearerToken(context)) { await SendProtobufAsync(context, UnauthorizedResponse(), 401).ConfigureAwait(false); return; }
        if (!string.Equals(context.Request.ContentType, "application/x-protobuf", StringComparison.OrdinalIgnoreCase))
        { await SendProtobufAsync(context, InvalidRequestResponse("RPC requests must use Content-Type application/x-protobuf."), 415).ConfigureAwait(false); return; }

        byte[]? body = await context.Request.ReadBodyAsync(context.Token).ConfigureAwait(false);
        if (body is null || body.Length == 0 || body.Length > RenderProtocol.MaxPipeFrameBytes)
        { await SendProtobufAsync(context, InvalidRequestResponse("The protobuf RPC request body has an invalid length."), 400).ConfigureAwait(false); return; }

        RenderRequestEnvelope request;
        try { request = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(body); }
        catch (Exception ex) { await SendProtobufAsync(context, InvalidRequestResponse("The request body is not a valid protobuf RPC envelope.", ex.Message), 400).ConfigureAwait(false); return; }
        RenderResponseEnvelope response = await dispatcher.DispatchAsync(request, context.Token).ConfigureAwait(false);
        await SendProtobufAsync(context, response, 200).ConfigureAwait(false);
    }

    private static async Task SendNotFoundAsync(HttpContextBase context)
    { context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); }

    private async Task HandleArtifactAsync(HttpContextBase context, string path)
    {
        if (!ValidateBearerToken(context)) { context.Response.StatusCode = 401; await context.Response.Send(context.Token).ConfigureAwait(false); return; }
        string[] parts = path["/render/artifact/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out Guid sessionId) || !Guid.TryParse(parts[1], out Guid artifactId))
        { context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); return; }

        try
        {
            var artifact = await _headlessService!.ReadArtifactAsync(sessionId, artifactId, context.Token).ConfigureAwait(false);
            byte[] content = artifact.Content;
            long start = 0, end = content.LongLength - 1;
            int statusCode = 200;
            if (TryParseRange(context.Request.RetrieveHeaderValue("Range"), content.LongLength, out long rangeStart, out long rangeEnd))
            { start = rangeStart; end = rangeEnd; statusCode = 206; }
            int length = checked((int)(end - start + 1));
            byte[] payload = new byte[length];
            Buffer.BlockCopy(content, checked((int)start), payload, 0, length);
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = artifact.ContentType;
            context.Response.Headers["Accept-Ranges"] = "bytes";
            if (statusCode == 206) context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{content.LongLength}";
            await SendBytesAsync(context, payload).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); }
        catch (DirectoryNotFoundException) { context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); }
    }

    private bool ValidateBearerToken(HttpContextBase context)
    {
        if (_rpcTokenHash is null) return false;
        string authorization = context.Request.Authorization?.BearerToken ?? string.Empty;
        string supplied = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..] : string.Empty;
        return CryptographicOperations.FixedTimeEquals(_rpcTokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
    }

    private static bool TryParseRange(string? value, long length, out long start, out long end)
    {
        start = 0; end = 0;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        string[] range = value[6..].Split('-', 2);
        if (range.Length != 2) return false;
        if (!long.TryParse(range[0], out start))
        {
            if (!long.TryParse(range[1], out long suffix) || suffix <= 0) return false;
            start = Math.Max(0, length - suffix); end = length - 1;
        }
        else if (!string.IsNullOrWhiteSpace(range[1]) && !long.TryParse(range[1], out end)) return false;
        else if (string.IsNullOrWhiteSpace(range[1])) end = length - 1;
        return start >= 0 && start < length && end >= start && end < length;
    }

    private static RenderResponseEnvelope UnauthorizedResponse() => new() { Error = new RemoteError { Code = RenderErrorCode.Unauthorized, Message = "A valid bearer token is required." } };
    private static RenderResponseEnvelope InvalidRequestResponse(string message, string details = "") => new() { Error = new RemoteError { Code = RenderErrorCode.InvalidRequest, Message = message, Details = details } };

    private static async Task SendJsonAsync<T>(HttpContextBase context, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    { context.Response.ContentType = "application/json"; await SendBytesAsync(context, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo)).ConfigureAwait(false); }

    private static async Task SendTextAsync(HttpContextBase context, string text, int statusCode)
    { context.Response.StatusCode = statusCode; context.Response.ContentType = "text/plain; charset=utf-8"; await SendBytesAsync(context, Encoding.UTF8.GetBytes(text)).ConfigureAwait(false); }

    private static async Task SendProtobufAsync(HttpContextBase context, RenderResponseEnvelope response, int statusCode)
    { context.Response.StatusCode = statusCode; context.Response.ContentType = "application/x-protobuf"; await SendBytesAsync(context, RenderRpcSerializer.Serialize(response)).ConfigureAwait(false); }

    private static async Task SendBytesAsync(HttpContextBase context, byte[] payload)
    { context.Response.ContentLength = payload.LongLength; await context.Response.Send(payload, context.Token).ConfigureAwait(false); }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebserverLite? server = _server; _server = null; ListenUri = null;
            server?.Stop(); server?.Dispose();
            await DisposeRuntimeAsync().ConfigureAwait(false);
        }
        finally { _lifecycleLock.Release(); }
    }

    private async ValueTask DisposeRuntimeAsync()
    {
        var headlessService = _headlessService;
        bool ownsHeadlessService = _ownsHeadlessService;
        var editingStateClient = _editingStateClient;
        var editingProjectClient = _editingProjectClient;
        var ownedRenderService = _ownedRenderService;
        var editingHost = _editingHost;
        _headlessService = null;
        _ownsHeadlessService = false;
        _rpcTokenHash = null;
        _editingStateClient = null;
        _editingProjectClient = null;
        _ownedRenderService = null;
        _editingHost = null;
        _editingDispatcher = null;

        if (ownsHeadlessService && headlessService is not null)
            await headlessService.DisposeAsync().ConfigureAwait(false);
        if (editingProjectClient is not null)
            await editingProjectClient.DisposeAsync().ConfigureAwait(false);
        if (editingStateClient is not null)
            await editingStateClient.DisposeAsync().ConfigureAwait(false);
        if (ownedRenderService is not null)
            await ownedRenderService.DisposeAsync().ConfigureAwait(false);
        if (editingHost is not null)
            await editingHost.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() { await StopAsync().ConfigureAwait(false); _lifecycleLock.Dispose(); }

    public static void ValidateListenUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The RPC listen address must be an absolute HTTP or HTTPS URL.", nameof(uri));
        if (!string.IsNullOrEmpty(uri.AbsolutePath.Trim('/')) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) throw new ArgumentException("The RPC listen address must not include a path, query, or fragment.", nameof(uri));
        if (uri.IsDefaultPort) throw new ArgumentException("The RPC listen address must include an explicit port.", nameof(uri));
        string host = uri.Host; string unbracketedHost = host.Trim('[', ']');
        if ((IPAddress.TryParse(unbracketedHost, out var address) && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))) || host.Contains('*', StringComparison.Ordinal) || host.Contains('+', StringComparison.Ordinal))
            throw new ArgumentException("Wildcard RPC listen addresses are not allowed; use a concrete host or IP address.", nameof(uri));
    }

    public static void ValidateRpcToken(string token)
    { if (string.IsNullOrEmpty(token) || token.Length < 32 || token.Any(char.IsWhiteSpace)) throw new ArgumentException("The RPC token must contain at least 32 non-whitespace characters.", nameof(token)); }

    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}
