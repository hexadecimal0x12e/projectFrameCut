using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WatsonWebserver.Core;
using WatsonWebserver.Lite;
using static System.Net.Mime.MediaTypeNames;
using WatsonHttpMethod = WatsonWebserver.Core.HttpMethod;

namespace projectFrameCut.IntegratedAPIServer;

public sealed partial class IntegratedApiServer : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private WebserverLite? _server;
    private byte[]? _rpcTokenHash;
    private HeadlessProjectService? _headlessService;
    private bool _ownsHeadlessService;
    private EditingServerHost? _editingHost;
    private EditingClient? _editingProjectClient;
    private EditingStateClient? _editingStateClient;
    private bool _ownsEditingStateClient;
    private RenderBackendService? _ownedRenderService;
    private IRpcDispatcher? _editingDispatcher;
    private ManagedProjectSessions? _projectSessions;
    private ProjectServerManifest? _serverManifest;
    private ProjectOpenLock? _startupLock;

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
        ValidateListenUri(options.ListenUri, allowAllInterfaces: options.ProjectSessions is not null && options.ServerManifest is not null);
        if (!string.IsNullOrEmpty(options.RpcToken)) ValidateRpcToken(options.RpcToken);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_server is not null) throw new InvalidOperationException("The integrated API server is already running.");
            if (string.Equals(options.ListenUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !IsLoopbackHost(options.ListenUri.Host))
                options.WarningSink?.Invoke("The integrated API server is listening on an unencrypted LAN HTTP endpoint. Credentials and project data are not protected in transit.");

            bool hasRpc = !string.IsNullOrEmpty(options.RpcToken);
            if (options.ProjectSessions is not null && (!hasRpc || options.ProjectRoot is not null || headlessServiceOverride is not null))
                throw new ArgumentException("Project management requires its own authenticated listener.");
            _projectSessions = options.ProjectSessions;
            _serverManifest = options.ServerManifest;
            _ownsHeadlessService = headlessServiceOverride is null && hasRpc;
            _rpcTokenHash = hasRpc ? SHA256.HashData(Encoding.UTF8.GetBytes(options.RpcToken!)) : null;

            if (hasRpc && _projectSessions is not null)
                _globalAssetHost = new(userDataRoot: options.UserDataRoot ?? options.DataRoot,
                    effects: options.EditingRuntime ?? projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance,
                    restrictedFiles: true, globalAssetsDatabasePath: options.GlobalAssetsDatabasePath);

            if (hasRpc && _projectSessions is null)
            {
                // Both endpoints are hosted by this process. Unless the caller
                // supplies a dispatcher (for example a proxy to the editing
                // worker), the editing backend runs in-process and owns the
                // project state consumed by the render backend.
                _editingDispatcher = options.EditingDispatcher;
                if (_editingDispatcher is null)
                {
                    var openLock = headlessServiceOverride?.StartupLock;
                    if (openLock is null && !string.IsNullOrWhiteSpace(options.ProjectRoot))
                        openLock = _startupLock = ProjectOpenLock.Acquire(options.ProjectRoot);
                    _editingHost = new EditingServerHost(options.ProjectRoot, options.UserDataRoot ?? options.DataRoot,
                        options.EditingRuntime ?? projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance, openLock,
                        restrictedFiles: true, globalAssetsDatabasePath: options.GlobalAssetsDatabasePath);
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
                    {
                        _editingStateClient = new EditingStateClient(_editingHost.ConnectRender("integrated-render"));
                        _ownsEditingStateClient = true;
                    }
                    else
                        _editingStateClient = options.EditingState;
                    _ownedRenderService = new RenderBackendService(stateRoot: options.DataRoot, editing: _editingStateClient);
                    _headlessService = new HeadlessProjectService(_ownedRenderService,
                        options.EditingRuntime ?? projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance,
                        options.GlobalAssetsDatabasePath);
                }
            }

            if (_editingProjectClient is not null && !string.IsNullOrWhiteSpace(options.ProjectRoot))
                await _editingProjectClient.OpenProjectAsync(new OpenEditingProjectRequest { ProjectRoot = options.ProjectRoot }, cancellationToken).ConfigureAwait(false);

            if (_headlessService is not null && !_headlessService.IsInitialized && !string.IsNullOrWhiteSpace(options.ProjectRoot))
                await _headlessService.InitializeAsync(options.ProjectRoot, cancellationToken,
                    projectFrameCut.Render.PluginIsolation.ProjectExternalSourceDatabase.ParseApprovals(options.ProjectRoot, options.AllowExternalSources),
                    _startupLock, borrowEditingLock: options.EditingDispatcher is not null).ConfigureAwait(false);
            if (_headlessService is not null && options.ExternalSourceAuthorizer is { } externalSourceAuthorizer)
                _headlessService.ExternalSourceAuthorizer = externalSourceAuthorizer;

            bool ssl = string.Equals(options.ListenUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var settings = new WebserverSettings(options.ListenUri.Host, options.ListenUri.Port, ssl);
            settings.IO.MaxRequestBodySize = RenderProtocol.MaxPipeFrameBytes;
            settings.IO.EnableKeepAlive = true;
            settings.Ssl.SslCertificate = options.SslCertificate;
            settings.Ssl.PfxCertificateFile = options.SslCertificateFile;
            settings.Ssl.PfxCertificatePassword = options.SslCertificatePassword;

            var server = new WebserverLite(settings, DispatchRequestAsync);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Watson's StartAsync waits for the TCP accept loop to exit.
                server.Start(cancellationToken);
            }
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
            if (_projectSessions is { } sessions)
            {
                if (context.Request.Method == WatsonHttpMethod.GET && path == "/server" && _serverManifest is { } manifest)
                {
                    if (!ValidateBearerToken(context))
                    {
                        context.Response.StatusCode = 401;
                        await context.Response.Send(context.Token).ConfigureAwait(false);
                        return;
                    }
                    context.Response.Headers["Cache-Control"] = "no-store";
                    await SendJsonAsync(context, manifest, IntegratedApiJsonContext.Default.ProjectServerManifest).ConfigureAwait(false);
                    return;
                }
                if (context.Request.Method == WatsonHttpMethod.POST && path == "/projects/rpc")
                {
                    await HandleRpcAsync(context, sessions).ConfigureAwait(false);
                    return;
                }
                if (path.StartsWith("/sessions/", StringComparison.Ordinal))
                {
                    await HandleSessionAsync(context, sessions, path).ConfigureAwait(false);
                    return;
                }
            }
            if (_editingDispatcher is { } editing
                && path.Split('/') is ["", "sessions", var sessionId, "assets", var asset]
                && Guid.TryParseExact(sessionId, "D", out var editingSessionId) && editingSessionId != Guid.Empty)
            {
                await HandleEditingAssetSessionAsync(context, editing, editingSessionId, asset).ConfigureAwait(false);
                return;
            }
            switch (context.Request.Method)
            {
                case WatsonHttpMethod.GET when path == "/":
                    if (Environment.GetEnvironmentVariables().Contains("INTEGRATEDAPI_NO_PLACEHOLDER"))
                    {
                        context.Response.StatusCode = 404;
                        await context.Response.Send(context.Token).ConfigureAwait(false);
                        return;
                    }
                    var ProgramConfig = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown config";
                    var ProgramCommit = (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.2+unknown commit").Split('+').Last();
                    var ProgramVersion = Assembly.GetEntryAssembly()?.GetName()?.Version ?? new(0, 0, 0, 0);
                    var ExecAssemblyName = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "projectFrameCut";
                    var AssemblyName = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "projectFrameCut";
                    var version = $"version {ProgramVersion} ({ProgramConfig}@{ProgramCommit})";
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await SendBytesAsync(context, Encoding.UTF8.GetBytes(string.Format(PlaceholderContent, ExecAssemblyName, AssemblyName, version))).ConfigureAwait(false);
                    break;
                case WatsonHttpMethod.GET when path == "/health":
                    await SendJsonAsync(context, new HealthResponse("ok", _projectSessions is null), IntegratedApiJsonContext.Default.HealthResponse).ConfigureAwait(false); return;
#if DEBUG
                case WatsonHttpMethod.GET when path == "/echo": await HandleEchoAsync(context).ConfigureAwait(false); return;
#endif
                case WatsonHttpMethod.POST when path == "/render/rpc": await HandleRenderRpcAsync(context).ConfigureAwait(false); return;
                case WatsonHttpMethod.POST when path == "/editing/rpc": await HandleEditingRpcAsync(context).ConfigureAwait(false); return;
                case WatsonHttpMethod.POST when path == "/assets/rpc": await HandleGlobalAssetsRpcAsync(context).ConfigureAwait(false); return;
                case WatsonHttpMethod.GET when path.StartsWith("/assets/", StringComparison.Ordinal):
                    await HandleGlobalAssetDownloadAsync(context, path).ConfigureAwait(false); return;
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
    {
        if (_editingDispatcher is { } dispatcher)
        {
            var isOwner = ValidateBearerToken(context);
            Guid sessionId = Guid.Empty;
            int sessionRole = 0;
            var authorized = isOwner;
            if (!authorized && _editingHost is not null)
            {
                var auth = _editingHost.AuthenticateBearerToken(BearerToken(context), "Http");
                if (auth.Accepted)
                {
                    authorized = true;
                    sessionId = auth.SessionId;
                    sessionRole = auth.Role;
                }
            }
            return HandleRpcAsync(context, (request, ct) =>
            {
                request.AuthenticatedSessionId = sessionId;
                request.AuthenticatedRole = sessionRole;
                return DispatchEditingHttpAsync(dispatcher, request, ct, serverToken: isOwner);
            }, authorized, context.Token);
        }
        if (_globalAssetHost is { } host)
            return HandleRpcAsync(context, (request, ct) => (EditingOperation)request.OperationCode is EditingOperation.ListTemplates or EditingOperation.GetTemplate or EditingOperation.ProjectResources
                ? host.RenderDispatcher.DispatchAsync(request, ct)
                : ValueTask.FromResult(ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "This endpoint accepts template and read-only resource library queries.")),
                ValidateBearerToken(context), context.Token);
        return SendNotFoundAsync(context);
    }

    private async Task HandleRpcAsync(HttpContextBase context, IRpcDispatcher dispatcher)
        => await HandleRpcAsync(context, dispatcher.DispatchAsync, ValidateBearerToken(context), context.Token).ConfigureAwait(false);

    private async Task HandleRpcAsync(HttpContextBase context,
        Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> dispatch, bool authorized, CancellationToken ct)
    {
        if (!authorized) { await SendProtobufAsync(context, UnauthorizedResponse(), 401).ConfigureAwait(false); return; }
        if (!string.Equals(context.Request.ContentType, "application/x-protobuf", StringComparison.OrdinalIgnoreCase))
        { await SendProtobufAsync(context, InvalidRequestResponse("RPC requests must use Content-Type application/x-protobuf."), 415).ConfigureAwait(false); return; }

        byte[]? body = await context.Request.ReadBodyAsync(ct).ConfigureAwait(false);
        if (body is null || body.Length == 0 || body.Length > RenderProtocol.MaxPipeFrameBytes)
        { await SendProtobufAsync(context, InvalidRequestResponse("The protobuf RPC request body has an invalid length."), 400).ConfigureAwait(false); return; }

        RenderRequestEnvelope request;
        try { request = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(body); }
        catch (Exception ex) { await SendProtobufAsync(context, InvalidRequestResponse("The request body is not a valid protobuf RPC envelope.", ex.Message), 400).ConfigureAwait(false); return; }
        RenderResponseEnvelope response = request.ProtocolVersion is < RenderProtocol.MinimumSupportedVersion or > RenderProtocol.CurrentVersion
            ? ProjectManagementService.Error(request, RenderErrorCode.ProtocolMismatch, "Unsupported RPC protocol version.")
            : await dispatch(request, ct).ConfigureAwait(false);
        await SendProtobufAsync(context, response, 200).ConfigureAwait(false);
    }

    private static async Task SendNotFoundAsync(HttpContextBase context)
    { context.Response.StatusCode = 404; await context.Response.Send(context.Token).ConfigureAwait(false); }

    private async Task HandleSessionAsync(HttpContextBase context, ManagedProjectSessions sessions, string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 4 || !Guid.TryParseExact(parts[2], "D", out var id))
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        var token = BearerToken(context);
        if (context.Request.Method == WatsonHttpMethod.POST && parts is ["", "sessions", _, "rpc"])
        {
            await HandleRpcAsync(context, (request, _) => sessions.DispatchSessionAsync(id, token, request),
                token.Length != 0, context.Token).ConfigureAwait(false);
            return;
        }
        if (parts is ["", "sessions", _, "assets" or "media", var asset])
        {
            await HandleSessionAssetsAsync(context, sessions, id, token, asset, renderMedia: parts[3] == "media").ConfigureAwait(false);
            return;
        }
        bool rpc = context.Request.Method == WatsonHttpMethod.POST && parts is ["", "sessions", _, "editing" or "render", "rpc"];
        bool artifact = context.Request.Method == WatsonHttpMethod.GET && parts is ["", "sessions", _, "render", "artifact", _, _];
        if (!rpc && !artifact) { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        using var session = sessions.Acquire(id, token, out var error);
        if (rpc)
        {
            await HandleRpcAsync(context, async (request, ct) =>
            {
                if (session is null) return ManagedProjectSessions.RouteError(request, error);
                if (request.OperationCode == (int)ProjectManagementOperation.ReadArtifactChunk)
                    return ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "Use the artifact endpoint.");
                using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, session.CancellationToken);
                var dispatcher = parts[3] == "editing" ? session.Editing : session.Rendering;
                if (dispatcher is null)
                    return ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "This session renders on the client.");
                try
                {
                    if (parts[3] == "editing")
                        return await DispatchEditingHttpAsync(dispatcher, request, requestLifetime.Token).ConfigureAwait(false);
                    return await dispatcher.DispatchAsync(request, requestLifetime.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { return ProjectManagementService.Failure(request, ex); }
            }, token.Length != 0, context.Token).ConfigureAwait(false);
            return;
        }
        if (session is null)
        {
            context.Response.StatusCode = error == RenderErrorCode.Unauthorized ? 401 : 404;
            await context.Response.Send(context.Token).ConfigureAwait(false);
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.Token, session.CancellationToken);
        if (session.Rendering is { } renderer && Guid.TryParse(parts[5], out var renderId) && Guid.TryParse(parts[6], out var artifactId))
        {
            await SendManagedArtifactAsync(context, renderer,
                new() { SessionId = renderId, ArtifactId = artifactId }, lifetime.Token).ConfigureAwait(false);
        }
        else await SendNotFoundAsync(context).ConfigureAwait(false);
    }

    private static async Task SendManagedArtifactAsync(HttpContextBase context, IRpcDispatcher renderer, ArtifactRequest artifact, CancellationToken ct)
    {
        await using var stream = new ArtifactReadStream(renderer, artifact, ct);
        ProjectArtifactChunk info;
        try { info = await stream.ReadChunkAsync(0, 0, ct).ConfigureAwait(false); }
        catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.ArtifactNotFound or RenderErrorCode.SessionNotFound)
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        long start = 0, count = info.Length;
        context.Response.ContentType = info.ContentType;
        context.Response.Headers["Accept-Ranges"] = "bytes";
        var range = context.Request.RetrieveHeaderValue("Range");
        if (!string.IsNullOrEmpty(range))
        {
            if (!TryParseRange(range, info.Length, out start, out var end))
            {
                context.Response.StatusCode = 416;
                context.Response.Headers["Content-Range"] = $"bytes */{info.Length}";
                await context.Response.Send(ct).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = 206;
            context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{info.Length}";
            count = end - start + 1;
        }
        stream.SetRange(start, count);
        if (count == 0) await context.Response.Send(ct).ConfigureAwait(false);
        else await context.Response.Send(count, stream, ct).ConfigureAwait(false);
    }

    public static string ArtifactContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        _ => "application/octet-stream"
    };

    private sealed class ArtifactReadStream(IRpcDispatcher renderer, ArtifactRequest artifact, CancellationToken lifetime) : Stream
    {
        private long _offset;
        private long _remaining;
        public void SetRange(long offset, long count) { _offset = offset; _remaining = count; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), lifetime).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = (int)Math.Min(_remaining, Math.Min(buffer.Length, ProjectArtifactChunkRequest.MaxBytes));
            if (count == 0) return 0;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
            var chunk = await ReadChunkAsync(_offset, count, linked.Token).ConfigureAwait(false);
            if (chunk.Content.Length == 0 || chunk.Content.Length > count) throw new IOException("The render artifact changed during download.");
            chunk.Content.AsMemory().CopyTo(buffer);
            _offset += chunk.Content.Length;
            _remaining -= chunk.Content.Length;
            return chunk.Content.Length;
        }

        public async ValueTask<ProjectArtifactChunk> ReadChunkAsync(long offset, int count, CancellationToken ct)
        {
            var response = await renderer.DispatchAsync(ProjectManagementClient.CreateRequest(ProjectManagementOperation.ReadArtifactChunk,
                new ProjectArtifactChunkRequest { Artifact = artifact, Offset = offset, Count = count }), ct).ConfigureAwait(false);
            ProjectManagementClient.ThrowIfError(response);
            return RenderRpcSerializer.Deserialize<ProjectArtifactChunk>(response.Payload);
        }
    }

    private async Task HandleArtifactAsync(HttpContextBase context, string path)
    {
        if (_headlessService is null) { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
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
        return CryptographicOperations.FixedTimeEquals(_rpcTokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(BearerToken(context))));
    }

    private static string BearerToken(HttpContextBase context)
    {
        string? header = context.Request.RetrieveHeaderValue("Authorization");
        if (header?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) return header[7..];
        var token = context.Request.Authorization?.BearerToken ?? "";
        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token[7..] : token;
    }

    private static bool TryParseRange(string? value, long length, out long start, out long end)
    {
        start = 0; end = 0;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        string[] range = value[6..].Split('-', 2);
        if (range.Length != 2) return false;
        if (range[0].Length == 0)
        {
            if (!long.TryParse(range[1], out long suffix) || suffix <= 0) return false;
            start = Math.Max(0, length - suffix); end = length - 1;
        }
        else if (!long.TryParse(range[0], out start)) return false;
        else if (range[1].Length == 0) end = length - 1;
        else if (!long.TryParse(range[1], out end)) return false;
        end = Math.Min(end, length - 1);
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
            try
            {
                if (server?.IsListening == true) server.Stop();
            }
            finally
            {
                try { server?.Dispose(); }
                finally { await DisposeRuntimeAsync().ConfigureAwait(false); }
            }
        }
        finally { _lifecycleLock.Release(); }
    }

    private async ValueTask DisposeRuntimeAsync()
    {
        var headlessService = _headlessService;
        bool ownsHeadlessService = _ownsHeadlessService;
        var editingStateClient = _editingStateClient;
        bool ownsEditingStateClient = _ownsEditingStateClient;
        var editingProjectClient = _editingProjectClient;
        var ownedRenderService = _ownedRenderService;
        var editingHost = _editingHost;
        var globalAssetHost = _globalAssetHost;
        _globalAssetHost = null;
        var projectSessions = _projectSessions;
        var startupLock = _startupLock;
        _projectSessions = null;
        _serverManifest = null;
        _startupLock = null;
        _headlessService = null;
        _ownsHeadlessService = false;
        _rpcTokenHash = null;
        _editingStateClient = null;
        _ownsEditingStateClient = false;
        _editingProjectClient = null;
        _ownedRenderService = null;
        _editingHost = null;
        _editingDispatcher = null;

        try
        {
            if (projectSessions is not null) await projectSessions.DisposeAsync().ConfigureAwait(false);
            if (ownsHeadlessService && headlessService is not null)
                await headlessService.DisposeAsync().ConfigureAwait(false);
            if (editingProjectClient is not null)
                await editingProjectClient.DisposeAsync().ConfigureAwait(false);
            if (ownsEditingStateClient && editingStateClient is not null)
                await editingStateClient.DisposeAsync().ConfigureAwait(false);
            if (ownedRenderService is not null)
                await ownedRenderService.DisposeAsync().ConfigureAwait(false);
            if (editingHost is not null)
                await editingHost.DisposeAsync().ConfigureAwait(false);
            if (globalAssetHost is not null)
                await globalAssetHost.DisposeAsync().ConfigureAwait(false);
        }
        finally { startupLock?.Dispose(); }
    }

    public async ValueTask DisposeAsync() { await StopAsync().ConfigureAwait(false); _lifecycleLock.Dispose(); }

    public static void ValidateListenUri(Uri uri)
        => ValidateListenUri(uri, allowAllInterfaces: false);

    private static void ValidateListenUri(Uri uri, bool allowAllInterfaces)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The RPC listen address must be an absolute HTTP or HTTPS URL.", nameof(uri));
        if (!string.IsNullOrEmpty(uri.AbsolutePath.Trim('/')) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) throw new ArgumentException("The RPC listen address must not include a path, query, or fragment.", nameof(uri));
        if (uri.IsDefaultPort) throw new ArgumentException("The RPC listen address must include an explicit port.", nameof(uri));
        string host = uri.Host; string unbracketedHost = host.Trim('[', ']');
        if (host.Contains('*', StringComparison.Ordinal) || host.Contains('+', StringComparison.Ordinal)
            || IPAddress.TryParse(unbracketedHost, out var address)
                && (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Any) && !allowAllInterfaces))
            throw new ArgumentException("The RPC listen address must use a concrete host or IP address. Project servers can also use 0.0.0.0.", nameof(uri));
    }

    public static void ValidateRpcToken(string token)
    { if (string.IsNullOrEmpty(token) || token.Length < 32 || token.Any(char.IsWhiteSpace)) throw new ArgumentException("The RPC token must contain at least 32 non-whitespace characters.", nameof(token)); }

    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    public const string PlaceholderContent =
//lang=html
"""
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>{0}</title>
</head>
<body>
<h1>{1}</h1>
<h1>{2}</h1>
<p>
This server is intended for use by the projectFrameCut application and its components. It does not provide a user interface.
</p>
<a href="pjfc:" style="display:inline-block;margin-top:1em;padding:0.5em 1em;background-color:#0078d4;color:white;text-decoration:none;border-radius:4px;">Launch projectFrameCut</a>
</body>
</html>
""";
}
