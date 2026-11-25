using System.Net;
using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Rpc;

public sealed class HttpRpcServer(IRpcDispatcher dispatcher)
{
    public async Task RunAsync(Uri address, string token, CancellationToken ct)
    {
        HttpRenderClientTransport.ValidateToken(token);
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("The RPC endpoint requires an absolute HTTP or HTTPS address.", nameof(address));
        using var listener = new HttpListener();
        var prefix = address.AbsoluteUri.TrimEnd('/') + "/";
        listener.Prefixes.Add(prefix);
        listener.Start();
        var route = new Uri(new Uri(prefix), "rpc").AbsolutePath;
        var secret = Encoding.UTF8.GetBytes("Bearer " + token);
        while (!ct.IsCancellationRequested)
        {
            var context = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            using var response = context.Response;
            var request = context.Request;
            if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != route)
            {
                response.StatusCode = 404;
                continue;
            }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Headers["Authorization"] ?? ""), secret))
            {
                response.StatusCode = 401;
                continue;
            }
            if (request.ContentLength64 is <= 0 or > RenderProtocol.MaxPipeFrameBytes)
            {
                response.StatusCode = 413;
                continue;
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                var frame = new byte[(int)request.ContentLength64];
                await request.InputStream.ReadExactlyAsync(frame, timeout.Token).ConfigureAwait(false);
                var envelope = RenderRpcSerializer.Deserialize<RenderRequestEnvelope>(frame);
                envelope.ClientId = request.Headers["X-projectFrameCut-Client"] ?? "";
                envelope.ConnectionId = Guid.NewGuid();
                var bytes = RenderRpcSerializer.Serialize(await dispatcher.DispatchAsync(envelope, timeout.Token).ConfigureAwait(false));
                response.ContentType = "application/x-protobuf";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            }
            catch (ProtoBuf.ProtoException) { response.StatusCode = 400; }
            catch (IOException) { }
            catch (HttpListenerException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }
}
