using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;

namespace projectFrameCut.Render.Compose;

/// <summary>Session-local, bounded cache of final mixed PCM, indexed by absolute timeline samples.</summary>
public sealed class AudioSampleSource(IClip[] clips, ISoundTrack[] tracks, int frameRate, int sampleRate = 48000, int channels = 2)
{
    internal static readonly object Sync = new();
    private const int ChunkSamples = 40960;
    private const int MaxChunks = 8;
    private readonly Lock gate = new();
    private readonly Dictionary<int, FloatAudioSamples> chunks = new();
    private readonly LinkedList<int> recent = new();
    private readonly Dictionary<ISoundTrack, (string? Path, long Length, DateTime Modified)> files = new();
    private Func<int, int, CancellationToken, FloatAudioSamples>? read;
    private int configuration;
    private bool reading;
    public int FrameRate => frameRate;
    public int SamplePerSecond => sampleRate;
    public int ChannelCount => channels;
    public uint? TotalProjectFrames { get; set; }
    internal uint GetTimelineFrameCount() => Math.Max(ValueProviderFrameContext.GetTimelineFrameCount(clips),
        (uint)Math.Min(uint.MaxValue, tracks.Where(t => t.Duration != uint.MaxValue)
            .Select(t => (ulong)t.StartFrame + t.Duration).DefaultIfEmpty(0UL).Max()));
    public Func<string>? Revision { get; set; }

    internal object DescribeHashInputs(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var active = tracks.Where(t => SoundTrackMetadata.ReadBool(t.ExtraData, SoundTrackMetadata.EnabledKey, true)).ToArray();
        if (active.Any(t => t is not NormalSoundTrack track
            || track.AudioSource is not { IsDeterministic: true, Disposed: false } && track.VirtualSource is not { IsDeterministic: true }
            || ClipInitializationFailure.HasDeferredFailures(t.ExtraData)
            || t.Effects is { Length: > 0 } && t.EffectsInstances is not { Length: > 0 }
            || t.EffectsInstances?.Any(e => e.Enabled && !e.IsDeterministic) == true))
            throw new FrameHashHelper.UnhashableInputException();
        var analysis = new FrameHashAnalysis(clips, token);
        return new
        {
            frameRate, sampleRate, channels,
            ProjectFrames = TotalProjectFrames ?? ValueProviderFrameContext.ProjectFrameCount,
            Revision = Revision?.Invoke(),
            Tracks = active.Select(t => new
            {
                State = FrameHashHelper.ReadProperties(t),
                File = FrameHashHelper.SourceFingerprint(t.FilePath),
                Source = ((NormalSoundTrack)t).AudioSource is { } audio
                    ? new { audio.TypeName, Module = audio.GetType().Module.ModuleVersionId, State = (object?)null }
                    : new { TypeName = ((NormalSoundTrack)t).VirtualSource!.TypeName,
                        Module = ((NormalSoundTrack)t).VirtualSource!.GetType().Module.ModuleVersionId,
                        State = (object?)FrameHashHelper.ReadProperties(((NormalSoundTrack)t).VirtualSource!) },
                Effects = (t.EffectsInstances ?? []).Where(e => e.Enabled)
                    .Select(e => FrameHashHelper.DescribeEffect(e,
                        t.EffectProviders?.Any(p => p.Id.ToString() == e.BindedEffectProvidingSystemID) == true)).ToArray(),
            }).ToArray(),
            Clips = clips.Select(c => new
            {
                c.Id, c.BindedSoundTrack, c.StartFrame, c.RelativeStartFrame, c.Duration, c.FrameTime,
                c.ExtraData,
                Speed = analysis.DescribeSpeed(c),
            }).ToArray(),
        };
    }

    private Func<IClip, int, int, FloatAudioSamples>? readClip;
    private int clipConfiguration;

    public IAudioSamples<float> ReadClipFrame(IClip clip, uint frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int start = checked((int)Math.Round((double)frame / frameRate * sampleRate));
        int end = checked((int)Math.Round(((double)frame + 1) / frameRate * sampleRate));
        lock (Sync)
        {
            var changed = new HashSet<ISoundTrack>();
            int current = GetConfiguration(changed);
            if (current != clipConfiguration) readClip = null;
            if (readClip is null)
            {
                foreach (var track in tracks.Where(t => (t.SamplePerSecond <= 0 || changed.Contains(t))
                    && SoundTrackMetadata.ReadBool(t.ExtraData, SoundTrackMetadata.EnabledKey, true)))
                    SoundTrackMetadata.ReInit(track);
                readClip = new AudioComposer<float> { Clips = clips, SoundTracks = tracks }.CreateClipSourceReader(frameRate, sampleRate, channels);
                clipConfiguration = GetConfiguration();
            }
            return readClip(clip, start, end - start);
        }
    }

    public IAudioSamples<float> ReadFrame(uint frame, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        int start = checked((int)Math.Round((double)frame / frameRate * sampleRate));
        int end = checked((int)Math.Round(((double)frame + 1) / frameRate * sampleRate));
        return ReadSamples(start, end - start, token);
    }

    public FloatAudioSamples ReadSamples(int start, int count, CancellationToken token)
    {
        using var project = ValueProviderFrameContext.PushProject(TotalProjectFrames
            ?? ValueProviderFrameContext.ProjectFrameCount ?? GetTimelineFrameCount());
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        int end = checked(start + count);
        var result = new FloatAudioSamples
        {
            Channels = Enumerable.Range(0, channels).Select(_ => new float[count]).ToArray(),
            SampleCount = count,
            SamplePerSecond = sampleRate,
        };
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (reading) throw new InvalidOperationException("Global mixed audio cannot depend on itself.");
            var changed = new HashSet<ISoundTrack>();
            int current = GetConfiguration(changed);
            if (read is not null && current != configuration)
            {
                read = null;
                chunks.Clear();
                lock (Sync) readClip = null;
                recent.Clear();
            }
            if (read is null)
            {
                lock (Sync)
                    foreach (var track in tracks)
                        if ((track.SamplePerSecond <= 0 || changed.Contains(track))
                            && SoundTrackMetadata.ReadBool(track.ExtraData, SoundTrackMetadata.EnabledKey, true)
                            && (!SoundTrackMetadata.IsSourceUnavailable(track.ExtraData) || changed.Contains(track)))
                        {
                            token.ThrowIfCancellationRequested();
                            SoundTrackMetadata.ReInit(track);
                        }
                read = new AudioComposer<float> { Clips = clips, SoundTracks = tracks }
                    .CreateSampleReader(frameRate, sampleRate, channels, out _);
                configuration = GetConfiguration();
            }
            for (int position = start; position < end;)
            {
                token.ThrowIfCancellationRequested();
                int chunkStart = position / ChunkSamples * ChunkSamples;
                if (!chunks.TryGetValue(chunkStart, out var chunk))
                {
                    reading = true;
                    try { chunk = read(chunkStart, Math.Min(ChunkSamples, int.MaxValue - chunkStart), token); }
                    finally { reading = false; }
                    if (chunks.Count >= MaxChunks)
                    {
                        chunks.Remove(recent.First!.Value);
                        recent.RemoveFirst();
                    }
                    chunks.Add(chunkStart, chunk);
                }
                recent.Remove(chunkStart);
                recent.AddLast(chunkStart);
                int length = Math.Min(end - position, chunk.SampleCount - (position - chunkStart));
                for (int c = 0; c < channels; c++)
                    chunk.Channels[c].AsSpan(position - chunkStart, length).CopyTo(result.Channels[c].AsSpan(position - start));
                position += length;
            }
        }
        return result;
    }

    private int GetConfiguration(HashSet<ISoundTrack>? changed = null)
    {
        lock (Sync) return GetConfigurationCore(changed);
    }

    private int GetConfigurationCore(HashSet<ISoundTrack>? changed)
    {
        var hash = new HashCode();
        hash.Add(Revision?.Invoke());
        hash.Add(TotalProjectFrames ?? ValueProviderFrameContext.ProjectFrameCount);
        foreach (var clip in clips)
        {
            hash.Add(clip.Id);
            hash.Add(clip.BindedSoundTrack);
            hash.Add(clip.EffectsInstances);
        }
        foreach (var track in tracks)
        {
            hash.Add(track.FilePath);
            hash.Add(track.StartFrame);
            hash.Add(track.RelativeStartFrame);
            hash.Add(track.Duration);
            hash.Add(track.Volume);
            hash.Add(track.Ratio);
            bool enabled = SoundTrackMetadata.ReadBool(track.ExtraData, SoundTrackMetadata.EnabledKey, true);
            hash.Add(enabled);
            hash.Add(track.EffectsInstances);
            if (!enabled || string.IsNullOrWhiteSpace(track.FilePath)) continue;
            var file = new FileInfo(track.FilePath);
            var stamp = (track.FilePath, file.Exists ? file.Length : -1, file.LastWriteTimeUtc);
            if (files.TryGetValue(track, out var previous) && previous != stamp) changed?.Add(track);
            files[track] = stamp;
            hash.Add(stamp);
        }
        return hash.ToHashCode();
    }
}

/// <summary>
/// Adapts a session-local <see cref="AudioSampleSource"/> to <see cref="IAudioSource{T}"/> so
/// <see cref="projectFrameCut.Render.RenderAPIBase.Context.IRenderContext.ComposedAudio"/> works
/// during single-frame preview and in-memory rendering without a pre-rendered audio file.
/// </summary>
internal sealed class AudioSampleSourceAdapter(AudioSampleSource source, CancellationToken cancellationToken = default) : IAudioSource<float>
{
    public bool IsDeterministic => true;
    public string[] PreferredExtension => [];

    public uint Duration
    {
        get
        {
            var frames = source.TotalProjectFrames ?? source.GetTimelineFrameCount();
            if (source.FrameRate <= 0) return 0;
            return (uint)Math.Min(uint.MaxValue, Math.Ceiling((double)frames / source.FrameRate));
        }
    }

    public double? DurationSeconds
    {
        get
        {
            var frames = source.TotalProjectFrames ?? source.GetTimelineFrameCount();
            return source.FrameRate > 0 ? (double)frames / source.FrameRate : null;
        }
    }

    public int ChannelCount => source.ChannelCount;
    public int SamplePerSecond => source.SamplePerSecond;
    public bool Disposed => false;

    public void Initialize() { }

    public IAudioSource<float> CreateNew(string newSource) =>
        throw new NotSupportedException("Composed preview audio does not support CreateNew.");

    public IAudioSamples<float> GetSample(uint startIndex, long count)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (count <= 0 || startIndex > int.MaxValue)
        {
            return new FloatAudioSamples
            {
                Channels = Enumerable.Range(0, Math.Max(1, source.ChannelCount)).Select(_ => Array.Empty<float>()).ToArray(),
                SampleCount = 0,
                SamplePerSecond = source.SamplePerSecond,
            };
        }

        int clampedCount = (int)Math.Min(count, int.MaxValue - (int)startIndex);
        return source.ReadSamples((int)startIndex, clampedCount, cancellationToken);
    }

    public float GetSingleSample(uint index)
    {
        var sample = GetSample(index, 1);
        return sample.SampleCount > 0 && sample.channelCount > 0 ? sample.GetSamples(0)[0] : 0f;
    }

    public void Dispose() { }
}
