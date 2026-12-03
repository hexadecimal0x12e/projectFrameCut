using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Rpc;

public sealed class HttpRenderClientTransport : IRenderTransport
{
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly Uri _baseUri;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly string _clientId;

    public HttpRenderClientTransport(Uri serverUri, string token, string clientId, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(serverUri);
        if (!serverUri.IsAbsoluteUri) throw new ArgumentException("The server URI must be absolute.", nameof(serverUri));
        ValidateToken(token);
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("Client ID is required.", nameof(clientId));

        _ownsClient = httpClient is null;
        _client = httpClient ?? new HttpClient();
        _baseUri = new Uri(serverUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        _authorization = new AuthenticationHeaderValue("Bearer", token);
        _clientId = clientId;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        request.Headers.Authorization = _authorization;
        request.Headers.UserAgent.ParseAdd("projectFrameCut-RPC/1.0");
        request.Headers.Add("X-projectFrameCut-Client", _clientId);
        return request;
    }

    public async ValueTask<RenderResponseEnvelope> SendAsync(
        RenderRequestEnvelope request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = CreateRequest(HttpMethod.Post, "rpc");
        var content = new RpcContent(RenderRpcSerializer.Serialize(request));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        message.Content = content;
        using var response = await SendRpcAsync(message, content, cancellationToken).ConfigureAwait(false);
        byte[] responsePayload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        HttpStatusCode? status = response.IsSuccessStatusCode ? null : response.StatusCode;

        if (responsePayload.Length == 0)
        {
            throw new HttpRequestException($"RPC server returned HTTP {(int)response.StatusCode} without a protobuf response.", null, status);
        }

        RenderResponseEnvelope envelope;
        try
        {
            envelope = RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(responsePayload);
        }
        catch (Exception ex)
        {
            throw new HttpRequestException($"RPC server returned an invalid protobuf response (HTTP {(int)response.StatusCode}).", ex, status);
        }

        return envelope;
    }

    private async Task<HttpResponseMessage> SendRpcAsync(HttpRequestMessage message, RpcContent content, CancellationToken ct)
    {
        try { return await _client.SendAsync(message, ct).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && !content.Started && ex.InnerException is TimeoutException)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, ex.Message, ex);
        }
    }

    private sealed class RpcContent(byte[] payload) : HttpContent
    {
        private volatile bool _started;
        internal bool Started => _started;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            _started = true;
            return stream.WriteAsync(payload.AsMemory(), ct).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = payload.LongLength;
            return true;
        }
    }

    public async ValueTask<byte[]> DownloadArtifactAsync(
        ArtifactRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = CreateRequest(HttpMethod.Get, $"artifact/{request.SessionId:D}/{request.ArtifactId:D}");
        using var response = await _client.SendAsync(message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Artifact download failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        return payload;
    }

    public async Task DownloadArtifactToAsync(ArtifactRequest request, Stream destination, CancellationToken ct = default)
    {
        using var message = CreateRequest(HttpMethod.Get, $"artifact/{request.SessionId:D}/{request.ArtifactId:D}");
        using var response = await _client.SendAsync(message,
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await CopyResponseBodyAsync(response.Content, destination, ct).ConfigureAwait(false);
    }

    public static async Task<long> CopyResponseBodyAsync(HttpContent content, Stream destination, CancellationToken ct,
        Action<long>? reportProgress = null)
    {
        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long transferred = 0;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(20));
                int count;
                try { count = await input.ReadAsync(buffer.AsMemory(0, 81920), idle.Token).ConfigureAwait(false); }
                catch (IOException ex) when (!ct.IsCancellationRequested)
                {
                    throw new HttpRequestException("The HTTP download was interrupted.", ex);
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0) return transferred;
                await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                transferred += count;
                reportProgress?.Invoke(transferred);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient) _client.Dispose();
        return ValueTask.CompletedTask;
    }

    public static void ValidateToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 32 || token.Any(char.IsWhiteSpace))
            throw new ArgumentException("The RPC token must contain at least 32 non-whitespace characters.", nameof(token));
    }
}
