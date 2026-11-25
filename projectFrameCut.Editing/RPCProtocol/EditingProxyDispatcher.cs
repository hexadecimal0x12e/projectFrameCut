using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;

namespace projectFrameCut.Editing;

/// <summary>
/// Forwards editing RPC envelopes to another editing RPC endpoint (pipe or Unix
/// socket). Lets an HTTP server host the editing endpoint while the project
/// state itself stays owned by the editing worker process.
/// </summary>
public sealed class EditingProxyDispatcher : IRpcDispatcher, IAsyncDisposable
{
    private readonly IRenderTransport _transport;

    public EditingProxyDispatcher(EditingPipeEndpoint endpoint, string clientId)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _transport = endpoint.UnixSocket
            ? new UnixSocketRenderClientTransport(endpoint.PipeName, endpoint.Token, clientId)
            : new NamedPipeRenderClientTransport(endpoint.PipeName, endpoint.Token, clientId);
    }

    public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
        => _transport.SendAsync(request, cancellationToken);

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
