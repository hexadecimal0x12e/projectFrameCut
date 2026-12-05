using projectFrameCut.Render.PluginIsolation;
using System.Net.Sockets;
using System.Threading.Channels;

namespace projectFrameCut.Platforms.Android;

internal sealed class AndroidWorkerConnection : IAsyncDisposable
{
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly Channel<AndroidWorkerResponse> _replies = Channel.CreateBounded<AndroidWorkerResponse>(1);
    private int _closed;

    private AndroidWorkerConnection(NetworkStream stream, AndroidWorkerEndpoint endpoint)
    {
        _stream = stream;
        Endpoint = endpoint;
        SessionDirectory = Path.Combine(endpoint.LaunchRoot, "sessions");
        LogPath = Path.Combine(endpoint.LaunchRoot, "worker-host.log");
        Completion = ReadResponsesAsync();
    }

    internal AndroidWorkerEndpoint Endpoint { get; }
    internal string SessionDirectory { get; }
    internal string LogPath { get; }
    internal bool IsConnected => Volatile.Read(ref _closed) == 0;
    internal Task Completion { get; }

    internal static async Task<AndroidWorkerConnection> ConnectAsync(AndroidWorkerEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        if (!AndroidWorkerProtocol.IsHash(endpoint.Key) || endpoint.Port is < 1024 or > 65535 || !Path.IsPathFullyQualified(endpoint.LaunchRoot))
            throw new InvalidDataException("Invalid Android worker endpoint.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return new(await AndroidWorkerProtocol.ConnectAsync(endpoint.Port, Convert.FromHexString(endpoint.Key), timeout.Token)
            .ConfigureAwait(false), endpoint);
    }

    internal async Task<AndroidWorkerResponse> SendAsync(AndroidWorkerRequest request, CancellationToken cancellationToken = default)
    {
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected) throw new IOException("The Android plugin worker service disconnected.");
            cancellationToken.ThrowIfCancellationRequested();
            // Once a request is written, consume its response before releasing the shared connection.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            AndroidWorkerResponse response;
            try
            {
                await AndroidWorkerProtocol.WriteAsync(_stream, request, timeout.Token).ConfigureAwait(false);
                response = await _replies.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                Close();
                throw;
            }
            if (response.Error is not null) throw new IOException(response.Error);
            return response;
        }
        finally { _requests.Release(); }
    }

    private async Task ReadResponsesAsync()
    {
        Exception? error = null;
        try
        {
            while (await AndroidWorkerProtocol.ReadAsync<AndroidWorkerResponse>(_stream, CancellationToken.None).ConfigureAwait(false) is { } response)
                if (!_replies.Writer.TryWrite(response)) throw new InvalidDataException("Unexpected Android plugin worker response.");
        }
        catch (Exception ex)
        {
            error = ex;
            if (IsConnected) Log(ex, "read replies from the Android plugin worker service");
        }
        finally
        {
            Close();
            _replies.Writer.TryComplete(error);
        }
    }

    internal void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await Completion.ConfigureAwait(false);
    }
}
