#if ANDROID
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Services;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace projectFrameCut.Platforms.Android;

internal sealed class AndroidPreviewAudioPlayer : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _receive;

    internal AndroidPreviewAudioPlayer(int port, string workerToken)
    {
        var key = AndroidPreviewAudioProtocol.GetKey(workerToken);
        _receive = Task.Run(() => RunAsync(port, key, _lifetime.Token));
    }

    private static async Task RunAsync(int port, byte[] key, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Each connection owns one AudioTrack. Closing it on stop or seek drops the old samples.
                await using var stream = await AndroidWorkerProtocol.ConnectAsync(port, key, token).ConfigureAwait(false);
                await PlayAsync(stream, token).ConfigureAwait(false);
            }
            catch (EndOfStreamException) { }
            catch (IOException ex) when (ex.InnerException is SocketException) { }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { return; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                Log(ex, "Android preview audio playback");
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task PlayAsync(Stream stream, CancellationToken token)
    {
        var initialization = await AndroidWorkerProtocol.ReadAsync<AndroidPreviewAudioRequest>(stream, token).ConfigureAwait(false);
        if (initialization is null) return;
        if (initialization.Command != AndroidPreviewAudioCommand.Initialize || initialization.Format.SampleRate is <= 0 or > 192000
            || initialization.Format.Channels is not (1 or 2))
            throw new InvalidDataException("Invalid Android preview audio format.");

        await using var sink = new AudioTrackPreviewAudioSink();
        await sink.InitializeAsync(initialization.Format, token).ConfigureAwait(false);
        await AndroidWorkerProtocol.WriteAsync(stream, new AndroidPreviewAudioReply(sink.GetClock()), token).ConfigureAwait(false);
        var samples = new float[AndroidPreviewAudioProtocol.MaxPacketSamples];
        var bytes = new byte[samples.Length * sizeof(float)];
        while (await AndroidWorkerProtocol.ReadAsync<AndroidPreviewAudioRequest>(stream, token).ConfigureAwait(false) is { } request)
        {
            switch (request.Command)
            {
                case AndroidPreviewAudioCommand.Write:
                    if (request.SampleCount <= 0 || request.SampleCount > samples.Length || request.SampleCount % initialization.Format.Channels != 0)
                        throw new InvalidDataException("Invalid Android preview audio sample count.");
                    var pcm = bytes.AsMemory(0, request.SampleCount * sizeof(float));
                    await stream.ReadExactlyAsync(pcm, token).ConfigureAwait(false);
                    pcm.Span.CopyTo(MemoryMarshal.AsBytes(samples.AsSpan(0, request.SampleCount)));
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(2));
                        await sink.WriteAsync(samples.AsMemory(0, request.SampleCount), timeout.Token).ConfigureAwait(false);
                    }
                    break;
                case AndroidPreviewAudioCommand.Start:
                    await sink.StartAsync(token).ConfigureAwait(false);
                    break;
                case AndroidPreviewAudioCommand.Pause:
                    await sink.PauseAsync(token).ConfigureAwait(false);
                    break;
                case AndroidPreviewAudioCommand.Resume:
                    await sink.ResumeAsync(token).ConfigureAwait(false);
                    break;
                case AndroidPreviewAudioCommand.Flush:
                    await sink.FlushAsync(token).ConfigureAwait(false);
                    break;
                case AndroidPreviewAudioCommand.SetVolume:
                    sink.SetVolume(request.Volume);
                    break;
                case AndroidPreviewAudioCommand.GetClock: break;
                default: throw new InvalidDataException("Invalid Android preview audio command.");
            }
            await AndroidWorkerProtocol.WriteAsync(stream, new AndroidPreviewAudioReply(sink.GetClock()), token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try { await _receive.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { _lifetime.Dispose(); }
    }
}
#endif
