using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;

namespace projectFrameCut.PowerShell;

internal sealed record RemoteServerManifest(Guid ServerId, string DisplayName, IReadOnlyList<Uri> Addresses);

/// <summary>
/// Shared HTTP client for the remote transports. Request timeouts are supplied by the
/// cmdlets; only the TCP connect step has a short timeout so an unreachable server fails
/// fast instead of blocking for the HttpClient default.
/// </summary>
internal static class RemoteHttp
{
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
}

internal static class RemoteServerAddress
{
    internal static Uri Parse(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0
            || uri.UserInfo.Length != 0
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0
            || !string.IsNullOrEmpty(uri.AbsolutePath.Trim('/')))
            throw new ArgumentException("The server address must be an absolute HTTP(S) base URL without a path, credentials, query, or fragment.",
                nameof(value));
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    }

    internal static Uri Combine(Uri root, string route)
    {
        string relative = route.Trim('/');
        return relative.Length == 0 ? root : new Uri(root, relative + "/");
    }
}

/// <summary>
/// A projectFrameCut HTTP RPC endpoint. Both the single-project headless server and one
/// session of a project server expose the same editing/render routes, so the transport can
/// be shared by all existing RPC clients.
/// </summary>
internal sealed class RemoteProjectTransport : IRenderTransport
{
    private readonly HttpRenderClientTransport _inner;

    internal RemoteProjectTransport(Uri endpoint, string token, string clientId)
    {
        Endpoint = endpoint;
        _inner = new HttpRenderClientTransport(endpoint, token, clientId, RemoteHttp.Client);
    }

    internal Uri Endpoint { get; }

    public ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        => _inner.SendAsync(request, cancellationToken);

    internal Task DownloadArtifactToAsync(ArtifactRequest request, Stream destination, CancellationToken cancellationToken)
        => _inner.DownloadArtifactToAsync(request, destination, cancellationToken);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// Address, credentials, and optional manifest of an IntegratedApiServer instance.
/// The manifest is absent for the single-project headless endpoint.
/// </summary>
internal sealed class RemoteProjectServer
{
    internal RemoteProjectServer(Uri address, string token, RemoteServerManifest? manifest, DaemonDescriptor? daemon = null)
    {
        Address = address;
        Token = token;
        Manifest = manifest;
        Daemon = daemon;
    }

    internal Uri Address { get; }
    internal string Token { get; }
    internal RemoteServerManifest? Manifest { get; }
    internal DaemonDescriptor? Daemon { get; }
    internal bool IsDaemon => Daemon is not null;
    internal bool IsProjectServer => IsDaemon || Manifest is not null;
    internal string Name => Manifest?.DisplayName ?? Address.Host;

    internal static RemoteProjectServer DiscoverDaemon(string executable, CancellationToken cancellationToken)
        => DaemonConnector.Discover(executable, cancellationToken);

    internal static RemoteProjectServer Discover(Uri address, string token, CancellationToken cancellationToken)
        => DiscoverAsync(address, token, cancellationToken).GetAwaiter().GetResult();

    internal static async Task<RemoteProjectServer> DiscoverAsync(Uri address, string token, CancellationToken cancellationToken)
    {
        HttpRenderClientTransport.ValidateToken(token);
        var manifest = await ReadManifestAsync(address, token, cancellationToken).ConfigureAwait(false);
        return new RemoteProjectServer(address, token, manifest);
    }

    internal IRenderTransport CreateTransport(string route, string? token = null, string? clientId = null)
        => IsDaemon
            ? new DaemonRouteTransport(Daemon!, route, token)
            : new RemoteProjectTransport(RemoteServerAddress.Combine(Address, route), token ?? Token,
                string.IsNullOrWhiteSpace(clientId) ? $"powershell-{Guid.NewGuid():N}" : clientId);

    internal ProjectManagementClient CreateManagementClient(string route, string? token = null, string? clientId = null)
        => new(CreateTransport(route, token, clientId));

    internal T Send<T>(string route, ProjectManagementOperation operation, ProjectManagementRequest? request,
        CancellationToken cancellationToken, string? token = null, string? clientId = null)
    {
        var client = CreateManagementClient(route, token, clientId);
        try
        {
            return client.SendAsync<T>(operation, request, cancellationToken).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal ProjectCatalog ListProjects(CancellationToken cancellationToken, string? clientId = null)
        => Send<ProjectCatalog>("projects", ProjectManagementOperation.ListProjects, null, cancellationToken, clientId: clientId);

    internal ProjectCatalogEntry ResolveProjectEntry(string projectIdOrName, CancellationToken cancellationToken)
    {
        if (!IsProjectServer)
            throw new InvalidOperationException($"'{Address}' is a single-project RPC server, not a project server.");
        if (string.IsNullOrWhiteSpace(projectIdOrName))
            throw new ArgumentException("Specify the remote project by its ID or name.", nameof(projectIdOrName));

        string raw = projectIdOrName.Trim();
        string value = raw;
        if (value.EndsWith(".pjfc", StringComparison.OrdinalIgnoreCase)) value = value[..^5];
        ProjectCatalog catalog = ListProjects(cancellationToken);
        ProjectCatalogEntry[] matches = catalog.Projects
            .Where(entry => entry.Id.Equals(value, StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
                || IsSamePath(entry.LocalPath, raw)
                || IsSamePath(entry.LocalPath, value))
            .ToArray();
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1)
            throw new InvalidOperationException($"The project name '{value}' is ambiguous on server '{Name}'. Use its project ID instead.");
        if (value.Length == 64 && value.All(Uri.IsHexDigit))
            return new ProjectCatalogEntry { Id = value, Name = value };
        string available = catalog.Projects.Count == 0
            ? "none"
            : string.Join(", ", catalog.Projects.Select(entry => $"{entry.Name} ({entry.Id})"));
        throw new InvalidOperationException($"The project '{value}' was not found on server '{Name}'. Available projects: {available}");
    }

    internal string ResolveProjectId(string projectIdOrName, CancellationToken cancellationToken)
        => ResolveProjectEntry(projectIdOrName, cancellationToken).Id;

    internal static bool IsSamePath(string? localPath, string value)
    {
        if (string.IsNullOrWhiteSpace(localPath) || string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            string candidate = Path.GetFullPath(value);
            string path = Path.GetFullPath(localPath);
            return string.Equals(path.TrimEnd(Path.DirectorySeparatorChar), candidate.TrimEnd(Path.DirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception) { return false; }
    }

    private static async Task<RemoteServerManifest?> ReadManifestAsync(Uri address, string token, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "server"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await RemoteHttp.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new RenderRpcException(new RemoteError { Code = RenderErrorCode.Unauthorized, Message = "A valid server token is required." });
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await ReadManifestAsync(stream, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            throw new InvalidDataException($"Invalid projectFrameCut server manifest at '{address}'.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"Timed out reading the server manifest at '{address}'.", ex);
        }
    }

    private static async Task<RemoteServerManifest> ReadManifestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        ManifestDto manifest = await JsonSerializer.DeserializeAsync<ManifestDto>(stream, options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The server manifest must be a JSON object.");
        if (manifest.ServerId == Guid.Empty)
            throw new InvalidDataException("serverId must be a non-empty UUID.");
        if (string.IsNullOrWhiteSpace(manifest.DisplayName))
            throw new InvalidDataException("displayName is required.");
        if (manifest.Addresses is not { Length: > 0 })
            throw new InvalidDataException("addresses must contain at least one server address.");
        Uri[] addresses = manifest.Addresses.Select(RemoteServerAddress.Parse).Distinct().ToArray();
        return new RemoteServerManifest(manifest.ServerId, manifest.DisplayName.Trim(), addresses);
    }

    private sealed class ManifestDto
    {
        public Guid ServerId { get; set; }
        public string DisplayName { get; set; } = "";
        public string[] Addresses { get; set; } = [];
    }
}

/// <summary>
/// Owns a managed project session on a project server. The session keeps the remote
/// editing and render workers alive while the PowerShell connection is active, and is
/// renewed in the background.
/// </summary>
internal sealed class RemoteProjectLease : IAsyncDisposable
{
    private readonly ProjectManagementClient _lease;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _heartbeat;
    private readonly int _timeoutSeconds;
    private int _disposed;

    private RemoteProjectLease(ProjectManagementClient lease, ManagedProjectSessionInfo info, string projectReference)
    {
        _lease = lease;
        SessionId = info.SessionId;
        Token = info.Token;
        ProjectId = projectReference;
        _timeoutSeconds = info.TimeoutSeconds;
        Route = $"sessions/{SessionId:D}/";
        _heartbeat = MaintainAsync();
    }

    internal Guid SessionId { get; }
    internal string Token { get; }
    internal string ProjectId { get; }
    internal string Route { get; }
    internal int TimeoutSeconds => _timeoutSeconds;

    internal static RemoteProjectLease Open(RemoteProjectServer server, string projectId, string? localPath, string clientId,
        CancellationToken cancellationToken)
        => OpenAsync(server, projectId, localPath, clientId, cancellationToken).GetAwaiter().GetResult();

    internal static async Task<RemoteProjectLease> OpenAsync(RemoteProjectServer server, string projectId, string? localPath,
        string clientId, CancellationToken cancellationToken)
    {
        await using var management = server.CreateManagementClient("projects", clientId: clientId);
        ManagedProjectSessionInfo info = await management.SendAsync<ManagedProjectSessionInfo>(
            ProjectManagementOperation.OpenProjectSession,
            new ProjectManagementRequest { ProjectId = projectId, LocalPath = localPath ?? "" },
            cancellationToken).ConfigureAwait(false);
        if (info.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(info.Token))
            throw new InvalidDataException("The project server returned an invalid project session.");
        var lease = new ProjectManagementClient(server.CreateTransport($"sessions/{info.SessionId:D}", info.Token, clientId));
        var session = new RemoteProjectLease(lease, info,
            string.IsNullOrWhiteSpace(projectId) ? localPath ?? "" : projectId);
        if (info.NeedsRecoveryChoice)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("This project requires recovery before it can be opened remotely.");
        }
        return session;
    }

    private async Task MaintainAsync()
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Clamp(_timeoutSeconds / 3.0, 0.25, 30));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                using var ping = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                ping.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_timeoutSeconds / 3.0, 0.25, 10)));
                try
                {
                    await _lease.SendAsync<EmptyResponse>(ProjectManagementOperation.RenewProjectSession,
                        cancellationToken: ping.Token).ConfigureAwait(false);
                }
                catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.SessionNotFound or RenderErrorCode.Unauthorized)
                {
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    if (_lifetime.IsCancellationRequested) return;
                }
                catch (Exception)
                {
                    // A malformed response must not fault the background task; the next
                    // tick retries and Dispose still closes the session.
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            try { await _heartbeat.ConfigureAwait(false); }
            catch (Exception) { }
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _lease.SendAsync<EmptyResponse>(ProjectManagementOperation.CloseProjectSession,
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.SessionNotFound) { }
            catch (Exception) { }
            await _lease.DisposeAsync().ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }
}

internal static class RemoteProjectConnector
{
    internal static Connection ConnectSingle(RemoteProjectServer server, CancellationToken cancellationToken)
        => Connection.OpenRemote(server, "", server.Token, null, cancellationToken);

    internal static Connection StartManaged(RemoteProjectServer server, string projectIdOrName, CancellationToken cancellationToken)
    {
        if (!server.IsProjectServer)
            throw new InvalidOperationException($"'{server.Address}' is a single-project RPC server, not a project server.");
        string projectId;
        string? localPath = null;
        if (server.IsDaemon && LooksLikeLocalPath(projectIdOrName))
        {
            try { projectId = server.ResolveProjectId(projectIdOrName, cancellationToken); }
            catch (InvalidOperationException)
            {
                // The local daemon also opens projects that are not under its catalog root.
                projectId = "";
                localPath = Path.GetFullPath(projectIdOrName);
            }
        }
        else projectId = server.ResolveProjectId(projectIdOrName, cancellationToken);
        string clientId = $"powershell-{Guid.NewGuid():N}";
        RemoteProjectLease lease = RemoteProjectLease.Open(server, projectId, localPath, clientId, cancellationToken);
        try
        {
            return Connection.OpenRemote(server, lease.Route, lease.Token, lease, cancellationToken);
        }
        catch
        {
            lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private static bool LooksLikeLocalPath(string value) =>
        Path.IsPathFullyQualified(value) || File.Exists(value) || Directory.Exists(value);
}
