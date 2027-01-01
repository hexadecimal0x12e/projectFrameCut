#if !HEADLESS
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;

namespace projectFrameCut.Services;

internal sealed class RemoteServerConnection : IProjectServerConnection
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3),
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    /// <summary>Used by operations that legitimately block the server for minutes, such as unpacking an uploaded project.</summary>
    private static readonly HttpClient LongHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3),
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = TimeSpan.FromMinutes(30) };
    private RouteState? _state;
    private readonly Uri _preferredAddress;

    private sealed record RouteState(ProjectServerManifest Manifest, Uri? ActiveAddress, Uri? FailedAddress = null);

    internal RemoteServerConnection(Uri address, string token, ProjectServerManifest? manifest = null, Uri? preferredAddress = null)
    {
        HttpRenderClientTransport.ValidateToken(token);
        Address = address;
        Token = token;
        _preferredAddress = preferredAddress is not null && manifest?.Addresses.Contains(preferredAddress) == true
            ? preferredAddress : address;
        if (manifest is not null) _state = new(manifest, null);
    }

    internal Uri Address { get; }
    public string Token { get; }
    public ProjectServerManifest? Manifest => Volatile.Read(ref _state)?.Manifest;
    public Guid CacheServerId => Manifest?.ServerId ?? RemoteAssetCache.GetAddressId(Address);
    internal Uri? ActiveAddress => Volatile.Read(ref _state)?.ActiveAddress;
    public string Name => Manifest?.DisplayName ?? Address.Host;
    public bool IsLocalDaemon => false;
    public IEnumerable<Uri> Addresses => (Manifest?.Addresses ?? []).Prepend(Address).Distinct();
    internal Action<Uri, ProjectServerManifest>? AddressChanged { private get; set; }

    internal static async Task<RemoteServerConnection> DiscoverAsync(Uri address, string token, CancellationToken ct = default)
    {
        HttpRenderClientTransport.ValidateToken(token);
        var manifest = await ReadManifestAsync(address, token, ct).ConfigureAwait(false);
        return new(address, token) { _state = manifest is null ? null : new(manifest, address) };
    }

    public IRenderTransport Connect(string route, string clientId, string? token = null) => Manifest is null
        ? CreateHttpTransport(Address, route, clientId, token)
        : new ServerRpcTransport(this, route, clientId, token);

    internal HttpRenderClientTransport CreateHttpTransport(Uri address, string route, string clientId, string? token = null,
        bool longRunning = false)
        => new(new Uri(address, route), token ?? Token, clientId, longRunning ? LongHttp : Manifest is null ? null : Http);

    internal async Task<T> SendAsync<T>(Func<Uri, CancellationToken, Task<T>> send, bool replayable, CancellationToken ct)
    {
        if (Volatile.Read(ref _state) is not { } initial)
            return await send(Address, ct).ConfigureAwait(false);

        var primary = initial.ActiveAddress ?? _preferredAddress;
        var candidates = initial.Manifest.Addresses.Append(Address).Prepend(primary)
            .Distinct().OrderBy(address => address == initial.FailedAddress);
        Exception? failure = null;
        foreach (var address in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var state = Volatile.Read(ref _state)!;
            var manifest = state.Manifest;
            if (address != state.ActiveAddress)
            {
                try
                {
                    var discovered = await ReadManifestAsync(address, Token, ct).ConfigureAwait(false);
                    if (discovered is null)
                        throw new InvalidDataException($"No projectFrameCut server manifest was found at '{address}'.");
                    if (discovered.ServerId != initial.Manifest.ServerId)
                        throw new InvalidDataException($"'{address}' identifies a different projectFrameCut server ({discovered.ServerId:D}).");
                    manifest = discovered;
                }
                catch (RenderRpcException ex) when (address != primary && ex.Error.Code == RenderErrorCode.Unauthorized)
                {
                    failure = new InvalidDataException($"Could not verify the identity of the server at '{address}'.", ex);
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && (ex is InvalidDataException || IsTransient(ex)))
                {
                    failure = ex;
                    continue;
                }
            }

            try
            {
                var result = await send(address, ct).ConfigureAwait(false);
                if (state.ActiveAddress != address)
                {
                    Volatile.Write(ref _state, new(manifest, address));
                    AddressChanged?.Invoke(address, manifest);
                }
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                if (state.ActiveAddress is null || state.ActiveAddress == address)
                    Interlocked.CompareExchange(ref _state, new(manifest, null, address), state);
                if (!replayable && !FailedToConnect(ex))
                    throw new IOException($"The connection to '{address}' was lost. The server may have completed the operation. Check its state before retrying.", ex);
                failure = ex;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new HttpRequestException($"Could not reach '{initial.Manifest.DisplayName}'. {failure?.Message}", failure);
    }

    internal static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException http => http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)http.StatusCode.GetValueOrDefault() >= 500,
        OperationCanceledException or HttpIOException or EndOfStreamException => true,
        _ => false
    };

    private static bool FailedToConnect(Exception ex)
        => ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError };

    private static async Task<ProjectServerManifest?> ReadManifestAsync(Uri address, string token, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "server"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new RenderRpcException(new() { Code = RenderErrorCode.Unauthorized, Message = "A valid server token is required." });
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await ProjectServerManifest.ReadAsync(stream, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new InvalidDataException($"Invalid projectFrameCut server manifest at '{address}'.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RemoteServerUnreachableException($"Timed out reading the server manifest at '{address}'.", ex);
        }
    }

    private sealed class ServerRpcTransport(RemoteServerConnection server, string route, string clientId, string? token) : IRenderTransport
    {
        public async ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken ct = default)
            => await server.SendAsync(async (address, cancellation) =>
            {
                var operation = (ProjectManagementOperation)request.OperationCode;
                await using var transport = server.CreateHttpTransport(address, route, clientId, token,
                    operation is ProjectManagementOperation.OpenRenderSession);
                using var timeout = operation is ProjectManagementOperation.RenewProjectSession or ProjectManagementOperation.OpenProjectSession or ProjectManagementOperation.OpenEditingSession
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
                timeout?.CancelAfter(TimeSpan.FromSeconds(operation == ProjectManagementOperation.RenewProjectSession ? 3 : 65));
                var response = await transport.SendAsync(request, timeout?.Token ?? cancellation).ConfigureAwait(false);
                if (response.Error is null && response.RequestId != request.RequestId)
                    throw new HttpRequestException("RPC response request ID mismatch.");
                return response;
            }, IsReplayable(request), ct).ConfigureAwait(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static bool IsReplayable(RenderRequestEnvelope request) => request.OperationCode switch
        {
            (int)ProjectManagementOperation.ListProjects or (int)ProjectManagementOperation.ReadProjectThumbnail
                or (int)ProjectManagementOperation.RenewProjectSession or (int)ProjectManagementOperation.CloseProjectSession => true,
            (int)EditingOperation.GetCapabilities or (int)EditingOperation.GetProjectState or (int)EditingOperation.GetRevision
                or (int)EditingOperation.GetRenderProjectState or (int)EditingOperation.GetProjectHistory
                or (int)EditingOperation.GetHistoryGraph or (int)EditingOperation.GetClipEffectPanel
                or (int)EditingOperation.GetAssetLibraries or (int)EditingOperation.ListTemplates
                or (int)EditingOperation.GetTemplate or (int)EditingOperation.ListTextStyles
                or (int)EditingOperation.GetSessionInfo or (int)EditingOperation.ListEditingSessions
                or (int)EditingOperation.GetClipLocks => true,
            (int)EditingOperation.ManageAssets => RenderRpcSerializer.Deserialize<AssetLibraryRequest>(request.Payload).Operation
                is AssetLibraryOperation.List or AssetLibraryOperation.Get or AssetLibraryOperation.CancelUpload,
            (int)EditingOperation.ProjectResources => RenderRpcSerializer.Deserialize<ProjectResourceRequest>(request.Payload).Operation
                is ProjectResourceOperation.ListLibraries or ProjectResourceOperation.Query or ProjectResourceOperation.Get
                    or ProjectResourceOperation.ReadPackage or ProjectResourceOperation.GetPreview,
            (int)RenderOperation.GetCapabilities or (int)RenderOperation.GetProjectSnapshot or (int)RenderOperation.GetTimeline
                or (int)RenderOperation.GetAssetMetadata or (int)RenderOperation.GetAvailableEffects or (int)RenderOperation.GetContentCatalog
                or (int)RenderOperation.GetJobStatus or (int)RenderOperation.ListRenderJobs or (int)RenderOperation.GetPreviewAudioClock
                or (int)RenderOperation.ListProjectExternalSources => true,
            _ => false
        };
    }
}

public class RemoteServerUnreachableException : HttpRequestException
{
    public RemoteServerUnreachableException(string message, Exception? inner = null) : base(message, inner) { }
}
#endif
