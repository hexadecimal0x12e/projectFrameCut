#if HEADLESS
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.PreviewAudio;
using projectFrameCut.Services;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace projectFrameCut;

internal sealed class AndroidShellPreviewAudioSinkFactory(TcpListener listener, string workerToken) : IAudioPreviewSinkFactory
{
    private readonly byte[] _key = AndroidPreviewAudioProtocol.GetKey(workerToken);

    public IAudioPreviewSink Create() => new AndroidShellPreviewAudioSink(listener, _key);
}

internal sealed class AndroidShellPreviewAudioSink(TcpListener listener, byte[] key) : IAudioPreviewSink
{
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly byte[] _pcm = new byte[AndroidPreviewAudioProtocol.MaxPacketSamples * sizeof(float)];
    private AndroidPreviewAudioReply _reply = new(Clock: default);
    private NetworkStream? _stream;
    private Task? _clockTask;
    private PreviewAudioFormat _format;
    private int _deviceError;

    public async ValueTask InitializeAsync(PreviewAudioFormat format, CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            _stream = await AndroidWorkerProtocol.AcceptAsync(listener, key, startup.Token).ConfigureAwait(false);
            _format = format;
            await SendAsync(new(AndroidPreviewAudioCommand.Initialize, Format: format), startup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out opening the Android preview audio socket.");
        }
        _clockTask = PollClockAsync();
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<float> samples, CancellationToken cancellationToken)
    {
        while (!samples.IsEmpty)
        {
            var count = Math.Min(samples.Length, AndroidPreviewAudioProtocol.MaxPacketSamples);
            await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var clock = GetClock();
                // Leave room in the two-second AudioTrack buffer so control commands can get through.
                if (!clock.IsPaused && clock.BufferedSamples + count / _format.Channels <= _format.SampleRate * 3 / 2)
                {
                    var pcm = _pcm.AsMemory(0, count * sizeof(float));
                    MemoryMarshal.AsBytes(samples.Span[..count]).CopyTo(pcm.Span);
                    await SendLockedAsync(new(AndroidPreviewAudioCommand.Write, SampleCount: count), cancellationToken, pcm).ConfigureAwait(false);
                    samples = samples[count..];
                    continue;
                }
            }
            finally { _commands.Release(); }
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask StartAsync(CancellationToken token) => SendAsync(new(AndroidPreviewAudioCommand.Start), token);
    public ValueTask PauseAsync(CancellationToken token) => SendAsync(new(AndroidPreviewAudioCommand.Pause), token);
    public ValueTask ResumeAsync(CancellationToken token) => SendAsync(new(AndroidPreviewAudioCommand.Resume), token);
    public ValueTask FlushAsync(CancellationToken token) => SendAsync(new(AndroidPreviewAudioCommand.Flush), token);
    public void SetVolume(float volume) => SendAsync(new(AndroidPreviewAudioCommand.SetVolume, Volume: volume), CancellationToken.None)
        .AsTask().GetAwaiter().GetResult();

    public PreviewAudioSinkClock GetClock()
    {
        int error = Volatile.Read(ref _deviceError);
        if (error != 0) throw new PreviewAudioDeviceUnavailableException(error);
        return Volatile.Read(ref _reply).Clock;
    }

    private async ValueTask SendAsync(AndroidPreviewAudioRequest request, CancellationToken token)
    {
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try { await SendLockedAsync(request, token).ConfigureAwait(false); }
        finally { _commands.Release(); }
    }

    private async ValueTask SendLockedAsync(AndroidPreviewAudioRequest request, CancellationToken token, ReadOnlyMemory<byte> pcm = default)
    {
        token.ThrowIfCancellationRequested();
        _lifetime.Token.ThrowIfCancellationRequested();
        var stream = _stream ?? throw new InvalidOperationException("The Android preview audio socket is not connected.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await AndroidWorkerProtocol.WriteAsync(stream, request, timeout.Token).ConfigureAwait(false);
            if (!pcm.IsEmpty) await stream.WriteAsync(pcm, timeout.Token).ConfigureAwait(false);
            var reply = await AndroidWorkerProtocol.ReadAsync<AndroidPreviewAudioReply>(stream, timeout.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The app closed the Android preview audio socket.");
            Volatile.Write(ref _reply, reply);
        }
        catch (Exception ex)
        {
            stream.Dispose();
            _lifetime.Token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _deviceError, ex.HResult, 0) == 0 && !token.IsCancellationRequested)
                Log(ex, "Android preview audio socket");
            token.ThrowIfCancellationRequested();
            throw new PreviewAudioDeviceUnavailableException(ex.HResult);
        }
    }

    private async Task PollClockAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        var request = new AndroidPreviewAudioRequest(AndroidPreviewAudioCommand.GetClock);
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                await SendAsync(request, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (PreviewAudioDeviceUnavailableException) { }
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        _lifetime.Cancel();
        _stream?.Dispose();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (_clockTask is not null) await _clockTask.ConfigureAwait(false);
        _commands.Dispose();
        _lifetime.Dispose();
    }
}
#endif
