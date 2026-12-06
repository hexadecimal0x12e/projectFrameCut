using projectFrameCut.Render.Compose;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;
using System.Collections.Concurrent;

namespace projectFrameCut.Render.PreviewAudio;

public sealed class PreviewAudioSession(IAudioPreviewSinkFactory sinkFactory, ISoundTrack[] soundTracks, uint duration, AudioSampleSource? audioSamples = null) : IAsyncDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    private const int OutputBlockFrames = SampleRate / 10;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _cancellation;
    private IAudioPreviewSink? _sink;
    private Task? _producer;
    private long _generation;
    private uint _startFrame;
    private int _frameRate = 30;
    private float _volume = 1;
    private bool _paused;
    private volatile bool _hasAudio;
    private int _deviceError;
    private long _playedSamples;

    internal bool ProducerCompleted => _producer is { IsCompleted: true };
    internal long Generation => Interlocked.Read(ref _generation);
    internal int DeviceError => Volatile.Read(ref _deviceError);

    public ValueTask<PreviewAudioState> StartAsync(uint startFrame, int frameRate, CancellationToken cancellationToken)
        => StartCoreAsync(startFrame, frameRate, false, cancellationToken);

    internal ValueTask<PreviewAudioState> RecoverAsync(uint startFrame, int frameRate, CancellationToken cancellationToken)
        => StartCoreAsync(startFrame, frameRate, _paused, cancellationToken);

    private async ValueTask<PreviewAudioState> StartCoreAsync(uint startFrame, int frameRate, bool paused, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            _generation++;
            _startFrame = startFrame;
            _frameRate = Math.Max(1, frameRate);
            _paused = paused;
            if (startFrame >= duration || !soundTracks.Any(track => SoundTrackMetadata.ReadBool(track.ExtraData, SoundTrackMetadata.EnabledKey, true)))
                return GetState();

            _cancellation = new CancellationTokenSource();
            _sink = sinkFactory.Create();
            await _sink.InitializeAsync(new PreviewAudioFormat(SampleRate, Channels), cancellationToken).ConfigureAwait(false);
            if (_volume != 1) _sink.SetVolume(_volume);
            if (paused) await _sink.PauseAsync(cancellationToken).ConfigureAwait(false);
            _hasAudio = true;
            _producer = StreamAsync(_sink, startFrame, _frameRate, _generation, _cancellation);
            return GetState();
        }
        catch (PreviewAudioDeviceUnavailableException ex)
        {
            await StopCoreAsync().ConfigureAwait(false);
            _paused = paused;
            Interlocked.Exchange(ref _deviceError, ex.HResult);
            return GetState();
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<PreviewAudioState> SetVolumeAsync(float volume, CancellationToken cancellationToken)
    {
        if (!float.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _volume = Math.Clamp(volume, 0f, 1f);
            try { _sink?.SetVolume(_volume); }
            catch (PreviewAudioDeviceUnavailableException ex) { Interlocked.Exchange(ref _deviceError, ex.HResult); }
            return GetState();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<PreviewAudioState> PauseAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _paused = true;
            if (_sink is not null && DeviceError == 0)
            {
                try { await _sink.PauseAsync(cancellationToken).ConfigureAwait(false); }
                catch (PreviewAudioDeviceUnavailableException ex) { Interlocked.Exchange(ref _deviceError, ex.HResult); }
            }
            return GetState();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<PreviewAudioState> ResumeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _paused = false;
            if (_sink is not null && DeviceError == 0)
            {
                try { await _sink.ResumeAsync(cancellationToken).ConfigureAwait(false); }
                catch (PreviewAudioDeviceUnavailableException ex) { Interlocked.Exchange(ref _deviceError, ex.HResult); }
            }
            return GetState();
        }
        finally { _gate.Release(); }
    }

    public ValueTask<PreviewAudioState> SeekAsync(uint startFrame, int frameRate, CancellationToken cancellationToken)
        => StartAsync(startFrame, frameRate, cancellationToken);

    public async ValueTask<PreviewAudioState> StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _generation++;
            await StopCoreAsync().ConfigureAwait(false);
            return GetState();
        }
        finally { _gate.Release(); }
    }

    public PreviewAudioState GetState(long generation = 0)
    {
        if (generation != 0 && generation != _generation)
            return new(_generation, _startFrame, SampleRate, Channels, 0, 0, false, false, false);
        var sink = _sink;
        PreviewAudioSinkClock clock = default;
        if (DeviceError == 0)
        {
            try
            {
                clock = sink?.GetClock() ?? default;
                Interlocked.Exchange(ref _playedSamples, clock.PlayedSamples);
            }
            catch (PreviewAudioDeviceUnavailableException ex) { Interlocked.Exchange(ref _deviceError, ex.HResult); }
            catch (ObjectDisposedException) { }
        }
        if (DeviceError != 0) clock = new(Interlocked.Read(ref _playedSamples), 0, false, true);
        return new(_generation, _startFrame, SampleRate, Channels, clock.PlayedSamples, clock.BufferedSamples,
            clock.IsRunning, _paused || clock.IsPaused, sink is not null && _hasAudio);
    }

    private async Task StreamAsync(IAudioPreviewSink sink, uint startFrame, int frameRate, long generation, CancellationTokenSource cancellation)
    {
        using var buffers = new BlockingCollection<FloatAudioSamples>(2);
        var token = cancellation.Token;
        var mixing = StartWorker(() =>
        {
            var source = audioSamples is { SamplePerSecond: SampleRate, ChannelCount: Channels } && audioSamples.FrameRate == frameRate
                ? audioSamples
                : new AudioSampleSource([], soundTracks, frameRate, SampleRate, Channels) { TotalProjectFrames = duration };
            int end = checked((int)Math.Round((double)duration / frameRate * SampleRate));
            for (int position = checked((int)Math.Round((double)startFrame / frameRate * SampleRate)); position < end;)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(SampleRate, end - position);
                buffers.Add(source.ReadSamples(position, count, token), token);
                position += count;
            }
            buffers.CompleteAdding();
        });
        var output = StartWorker(() =>
        {
            var interleaved = new float[OutputBlockFrames * Channels];
            bool started = false;
            foreach (var samples in buffers.GetConsumingEnumerable(token))
            {
                for (int position = 0; position < samples.SampleCount; position += OutputBlockFrames)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(OutputBlockFrames, samples.SampleCount - position);
                    for (int i = 0; i < count; i++)
                    {
                        interleaved[i * Channels] = samples.Channels[0][position + i];
                        interleaved[i * Channels + 1] = samples.Channels[1][position + i];
                    }
                    sink.WriteAsync(interleaved.AsMemory(0, count * Channels), token).AsTask().GetAwaiter().GetResult();
                }
                if (started) continue;
                token.ThrowIfCancellationRequested();
                sink.StartAsync(token).AsTask().GetAwaiter().GetResult();
                started = true;
            }
        });
        await Task.WhenAll(mixing, output).ConfigureAwait(false);

        Task StartWorker(Action work) => Task.Factory.StartNew(() =>
        {
            try
            {
                try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
                work();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (PreviewAudioDeviceUnavailableException ex)
            {
                Interlocked.Exchange(ref _deviceError, ex.HResult);
                cancellation.Cancel();
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _hasAudio = false;
                cancellation.Cancel();
                Log(ex, $"Preview audio generation {generation}", this);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async ValueTask StopCoreAsync()
    {
        _cancellation?.Cancel();
        if (_sink is not null)
        {
            try { await _sink.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }
        if (_producer is not null)
        {
            try { await _producer.ConfigureAwait(false); } catch { }
        }
        if (_sink is not null)
        {
            try { await _sink.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _cancellation?.Dispose();
        _cancellation = null;
        _producer = null;
        _sink = null;
        _paused = false;
        _hasAudio = false;
        Interlocked.Exchange(ref _deviceError, 0);
        Interlocked.Exchange(ref _playedSamples, 0);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}

public readonly record struct PreviewAudioState(
    long Generation, uint StartFrame, int SampleRate, int Channels, long PlayedSamples,
    long BufferedSamples, bool IsRunning, bool IsPaused, bool HasAudio);
