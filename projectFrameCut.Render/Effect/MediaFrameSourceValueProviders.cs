using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

internal static class MediaSourceValueProviderHelper
{
    internal static bool TryResolvePath(
        DynamicValueProviderEffectFieldDescriptor[] inputs,
        Dictionary<string, object> parameters,
        string key,
        out string path,
        out ValueProviderFieldPayload errorOrInactive)
    {
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, parameters, key, out var payload, out var unconnected, out errorOrInactive))
        {
            var raw = ValueProviderFieldPayloadHelper.ToObject(payload);
            path = raw?.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(path))
            {
                errorOrInactive = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);
                return false;
            }
            return true;
        }

        path = string.Empty;
        if (unconnected)
            errorOrInactive = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected);
        return false;
    }

    internal static DynamicValueProviderEffectFieldDescriptor[] AllOutputsWith(
        EffectExecutionContext context,
        string primaryKey,
        EffectArgumentFieldType primaryType,
        string countKey,
        ValueProviderFieldPayload payload)
    {
        if (context.OutputTypes.Count == 0)
        {
            return
            [
                new(primaryKey, primaryType, payload),
                new(countKey, EffectArgumentFieldType.Long, payload),
            ];
        }

        var result = new DynamicValueProviderEffectFieldDescriptor[context.OutputTypes.Count];
        int i = 0;
        foreach (var (key, type) in context.OutputTypes)
            result[i++] = new(key, type, payload);
        return result;
    }
}

#region VideoFramesSource

/// <summary>
/// A full dynamic value provider effect that opens a video file and exposes its FP16 frames
/// as a read-only dynamic array (<c>Func&lt;int, ValueProviderFieldPayload&gt;</c>) along with <c>TotalFrames</c>.
/// </summary>
public sealed class VideoFramesSourceEffect : IFullDynamicValueProviderEffect, IDisposable
{
    private readonly Func<string, IVideoSource<Half>> _decoderFactory;
    private readonly Lock _gate = new();
    private string? _openedPath;
    private IVideoSource<Half>? _decoder;
    private bool _disposed;

    public VideoFramesSourceEffect() : this(path => new DecoderContextFP16(path)) { }

    internal VideoFramesSourceEffect(Func<string, IVideoSource<Half>> decoderFactory)
    {
        _decoderFactory = decoderFactory ?? throw new ArgumentNullException(nameof(decoderFactory));
    }

    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Video Frames Source";
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TypeName => VideoFramesSourceProvider.ProviderTypeName;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsReorderable => false;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new VideoFramesSourceEffect(_decoderFactory) { Parameters = parameters ?? new() };

    public void Initialize() { }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(
        EffectExecutionContext context,
        DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (!MediaSourceValueProviderHelper.TryResolvePath(
                inputs,
                Parameters,
                VideoFramesSourceProvider.FilePathKey,
                out var path,
                out var errorOrInactive))
        {
            return MediaSourceValueProviderHelper.AllOutputsWith(
                context,
                VideoFramesSourceProvider.FramesKey,
                EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                VideoFramesSourceProvider.TotalFramesKey,
                errorOrInactive);
        }

        try
        {
            var decoder = EnsureDecoder(path);
            long totalFrames = decoder.TotalFrames;

            Func<int, ValueProviderFieldPayload> framesGetter = index =>
            {
                if (index < 0 || (totalFrames >= 0 && index >= totalFrames))
                    return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

                try
                {
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (_decoder is null || !ReferenceEquals(_decoder, decoder))
                            return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

                        IPicture<Half> frame = decoder.GetFrame((uint)index);
                        return frame is null
                            ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput)
                            : (IPicture)frame;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return ValueProviderFieldPayloadHelper.Failed(ex);
                }
            };

            return
            [
                new(VideoFramesSourceProvider.FramesKey,
                    EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                    framesGetter),
                new(VideoFramesSourceProvider.TotalFramesKey,
                    EffectArgumentFieldType.Long,
                    totalFrames),
            ];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return MediaSourceValueProviderHelper.AllOutputsWith(
                context,
                VideoFramesSourceProvider.FramesKey,
                EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                VideoFramesSourceProvider.TotalFramesKey,
                ValueProviderFieldPayloadHelper.Failed(ex));
        }
    }

    private IVideoSource<Half> EnsureDecoder(string path)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_decoder is not null && !_decoder.Disposed && string.Equals(_openedPath, path, StringComparison.Ordinal))
                return _decoder;

            _decoder?.Dispose();
            _decoder = null;
            _openedPath = null;

            var created = _decoderFactory(path);
            _decoder = created;
            _openedPath = path;
            return created;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _decoder?.Dispose();
            _decoder = null;
            _openedPath = null;
        }
    }
}

/// <summary>
/// Provider for <see cref="VideoFramesSourceEffect"/> (<c>VideoFramesSource</c>).
/// </summary>
public sealed class VideoFramesSourceProvider : EffectProviderBase
{
    public const string ProviderTypeName = "VideoFramesSource";
    public const string FilePathKey = "FilePath";
    public const string FramesKey = "Frames";
    public const string TotalFramesKey = "TotalFrames";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public VideoFramesSourceProvider() => Name = "Video Frames Source";
    public override string TypeName => ProviderTypeName;
    public override EffectType TypeOfEffect => EffectType.FullDynamicValueProviderEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>();

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(FilePathKey, EffectArgumentFieldType.String | EffectArgumentFieldType.Mandatory, "", remarks: "Path to the video file to open."),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [FramesKey] = Field(FramesKey, EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array, ""),
            [TotalFramesKey] = Field(TotalFramesKey, EffectArgumentFieldType.Long, "0"),
        };

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.FullDynamicValueProvider];
}

#endregion

#region AudioSamplesSource

/// <summary>
/// A full dynamic value provider effect that opens an audio file and exposes its float32 audio samples
/// as a read-only dynamic array (<c>Func&lt;int, ValueProviderFieldPayload&gt;</c>) along with <c>TotalSamples</c>.
/// </summary>
public sealed class AudioSamplesSourceEffect : IFullDynamicValueProviderEffect, IDisposable
{
    private readonly Func<string, IAudioSource<float>> _decoderFactory;
    private readonly Lock _gate = new();
    private string? _openedPath;
    private IAudioSource<float>? _decoder;
    private bool _disposed;

    public AudioSamplesSourceEffect() : this(path => new Float32bitAudioDecoder(path)) { }

    internal AudioSamplesSourceEffect(Func<string, IAudioSource<float>> decoderFactory)
    {
        _decoderFactory = decoderFactory ?? throw new ArgumentNullException(nameof(decoderFactory));
    }

    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Audio Samples Source";
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TypeName => AudioSamplesSourceProvider.ProviderTypeName;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsReorderable => false;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new AudioSamplesSourceEffect(_decoderFactory) { Parameters = parameters ?? new() };

    public void Initialize() { }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(
        EffectExecutionContext context,
        DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (!MediaSourceValueProviderHelper.TryResolvePath(
                inputs,
                Parameters,
                AudioSamplesSourceProvider.FilePathKey,
                out var path,
                out var errorOrInactive))
        {
            return MediaSourceValueProviderHelper.AllOutputsWith(
                context,
                AudioSamplesSourceProvider.SamplesKey,
                EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                AudioSamplesSourceProvider.TotalSamplesKey,
                errorOrInactive);
        }

        int samplesPerChunk = 1;
        if (CollectionTypeResolutionHelper.TryResolveInput(
                inputs,
                Parameters,
                AudioSamplesSourceProvider.SamplesPerChunkKey,
                out var chunkPayload,
                out var chunkUnconnected,
                out var chunkErr))
        {
            if (CollectionTypeResolutionHelper.TryReadInt(ValueProviderFieldPayloadHelper.ToObject(chunkPayload), out var parsedChunk) && parsedChunk > 0)
                samplesPerChunk = parsedChunk;
        }
        else if (!chunkUnconnected)
        {
            return MediaSourceValueProviderHelper.AllOutputsWith(
                context,
                AudioSamplesSourceProvider.SamplesKey,
                EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                AudioSamplesSourceProvider.TotalSamplesKey,
                chunkErr);
        }

        try
        {
            var decoder = EnsureDecoder(path);
            long totalSamples = ComputeTotalSamples(decoder);

            Func<int, ValueProviderFieldPayload> samplesGetter = index =>
            {
                if (index < 0 || (totalSamples >= 0 && index >= totalSamples))
                    return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

                try
                {
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (_decoder is null || !ReferenceEquals(_decoder, decoder))
                            return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

                        long count = totalSamples >= 0
                            ? Math.Min(samplesPerChunk, totalSamples - index)
                            : samplesPerChunk;

                        IAudioSamples<float> samples = decoder.GetSample((uint)index, count);
                        return samples is null
                            ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput)
                            : ValueProviderFieldPayloadHelper.FromObject(samples);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return ValueProviderFieldPayloadHelper.Failed(ex);
                }
            };

            return
            [
                new(AudioSamplesSourceProvider.SamplesKey,
                    EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                    samplesGetter),
                new(AudioSamplesSourceProvider.TotalSamplesKey,
                    EffectArgumentFieldType.Long,
                    totalSamples),
            ];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return MediaSourceValueProviderHelper.AllOutputsWith(
                context,
                AudioSamplesSourceProvider.SamplesKey,
                EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                AudioSamplesSourceProvider.TotalSamplesKey,
                ValueProviderFieldPayloadHelper.Failed(ex));
        }
    }

    private static long ComputeTotalSamples(IAudioSource<float> decoder)
    {
        if (decoder.DurationSeconds is double seconds && double.IsFinite(seconds) && seconds >= 0 && decoder.SamplePerSecond > 0)
            return (long)Math.Round(seconds * decoder.SamplePerSecond, MidpointRounding.AwayFromZero);
        return -1L;
    }

    private IAudioSource<float> EnsureDecoder(string path)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_decoder is not null && !_decoder.Disposed && string.Equals(_openedPath, path, StringComparison.Ordinal))
                return _decoder;

            _decoder?.Dispose();
            _decoder = null;
            _openedPath = null;

            var created = _decoderFactory(path);
            _decoder = created;
            _openedPath = path;
            return created;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _decoder?.Dispose();
            _decoder = null;
            _openedPath = null;
        }
    }
}

/// <summary>
/// Provider for <see cref="AudioSamplesSourceEffect"/> (<c>AudioSamplesSource</c>).
/// </summary>
public sealed class AudioSamplesSourceProvider : EffectProviderBase
{
    public const string ProviderTypeName = "AudioSamplesSource";
    public const string FilePathKey = "FilePath";
    public const string SamplesPerChunkKey = "SamplesPerChunk";
    public const string SamplesKey = "Samples";
    public const string TotalSamplesKey = "TotalSamples";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public AudioSamplesSourceProvider() => Name = "Audio Samples Source";
    public override string TypeName => ProviderTypeName;
    public override EffectType TypeOfEffect => EffectType.FullDynamicValueProviderEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>();

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(FilePathKey, EffectArgumentFieldType.String | EffectArgumentFieldType.Mandatory, "", remarks: "Path to the audio file to open."),
        Field(SamplesPerChunkKey, EffectArgumentFieldType.Integer, "1", remarks: "Number of samples returned per dynamic array access starting at the requested sample index."),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [SamplesKey] = Field(SamplesKey, EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array, ""),
            [TotalSamplesKey] = Field(TotalSamplesKey, EffectArgumentFieldType.Long, "0"),
        };

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.FullDynamicValueProvider];
}

#endregion

#region RenderContextFramesSource

/// <summary>
/// A parameterless full dynamic value provider effect that exposes frames rendered via
/// <see cref="IRenderContext.Current"/> as a read-only dynamic array (<c>Func&lt;int, ValueProviderFieldPayload&gt;</c>).
/// Returns inactive when <see cref="IRenderContext.Current"/> is unavailable.
/// </summary>
public sealed class RenderContextFramesSourceEffect : IFullDynamicValueProviderEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => false;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Render Context Frames Source";
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TypeName => RenderContextFramesSourceProvider.ProviderTypeName;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsReorderable => false;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new RenderContextFramesSourceEffect { Parameters = parameters ?? new() };

    public void Initialize() { }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(
        EffectExecutionContext context,
        DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1
            ? context.OutputTypes.Keys.First()
            : RenderContextFramesSourceProvider.FramesKey;
        var outType = context.OutputTypes.GetValueOrDefault(
            outKey,
            EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array);

        var renderContext = IRenderContext.Current;
        if (renderContext is null)
        {
            return
            [
                new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope)),
            ];
        }

        var token = context.CancellationToken;
        Func<int, ValueProviderFieldPayload> framesGetter = index =>
        {
            if (index < 0)
                return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

            try
            {
                token.ThrowIfCancellationRequested();
                IPicture? frame = renderContext.RenderSpecificFrame((uint)index, token);
                return frame is null
                    ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput)
                    : frame;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ValueProviderFieldPayloadHelper.Failed(ex);
            }
        };

        return [new(outKey, outType, framesGetter)];
    }
}

/// <summary>
/// Provider for <see cref="RenderContextFramesSourceEffect"/> (<c>RenderContextFramesSource</c>).
/// </summary>
public sealed class RenderContextFramesSourceProvider : EffectProviderBase
{
    public const string ProviderTypeName = "RenderContextFramesSource";
    public const string FramesKey = "Frames";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => false;
    public RenderContextFramesSourceProvider() => Name = "Render Context Frames Source";
    public override string TypeName => ProviderTypeName;
    public override EffectType TypeOfEffect => EffectType.FullDynamicValueProviderEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>();

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(FramesKey, EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.FullDynamicValueProvider];
}

#endregion

#region RenderContextAudioSource

/// <summary>
/// A parameterless full dynamic value provider effect that exposes per-frame composed audio samples via
/// <see cref="IRenderContext.Current"/> as a read-only dynamic array (<c>Func&lt;int, ValueProviderFieldPayload&gt;</c>).
/// Returns inactive when <see cref="IRenderContext.Current"/> or its <see cref="IRenderContext.ComposedAudio"/> is unavailable.
/// </summary>
public sealed class RenderContextAudioSourceEffect : IFullDynamicValueProviderEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => false;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Render Context Audio Source";
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TypeName => RenderContextAudioSourceProvider.ProviderTypeName;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsReorderable => false;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new RenderContextAudioSourceEffect { Parameters = parameters ?? new() };

    public void Initialize() { }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(
        EffectExecutionContext context,
        DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1
            ? context.OutputTypes.Keys.First()
            : RenderContextAudioSourceProvider.SamplesKey;
        var outType = context.OutputTypes.GetValueOrDefault(
            outKey,
            EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array);

        var renderContext = IRenderContext.Current;
        var audio = renderContext?.ComposedAudio;
        if (renderContext is null || audio is null)
        {
            return
            [
                new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope)),
            ];
        }

        double spf = renderContext.TargetSecondPerFrame;
        int sampleRate = audio.SamplePerSecond;
        long samplesPerFrame = spf > 0 && double.IsFinite(spf) && sampleRate > 0
            ? Math.Max(1L, (long)Math.Round(spf * sampleRate, MidpointRounding.AwayFromZero))
            : -1L;

        Func<int, ValueProviderFieldPayload> samplesGetter = frameIndex =>
        {
            if (frameIndex < 0 || samplesPerFrame <= 0)
                return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

            long startSample = (long)frameIndex * samplesPerFrame;
            if (startSample < 0 || startSample > uint.MaxValue)
                return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

            try
            {
                IAudioSamples? samples = audio.GetSample((uint)startSample, samplesPerFrame);
                if (samples is null)
                    return ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);

                IAudioSamples<float> floatSamples = ToFloatSamples(samples);
                return ValueProviderFieldPayloadHelper.FromObject(floatSamples);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ValueProviderFieldPayloadHelper.Failed(ex);
            }
        };

        return [new(outKey, outType, samplesGetter)];
    }

    private static IAudioSamples<float> ToFloatSamples(IAudioSamples samples)
    {
        if (samples is IAudioSamples<float> typed)
            return typed;

        int channels = samples.channelCount;
        var converted = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            var src = samples.GetSamples(c);
            var dst = new float[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = Convert.ToSingle(src[i]);
            converted[c] = dst;
        }

        return new FloatAudioSamples
        {
            Channels = converted,
            SampleCount = samples.SampleCount,
            SamplePerSecond = samples.SamplePerSecond,
        };
    }
}

/// <summary>
/// Provider for <see cref="RenderContextAudioSourceEffect"/> (<c>RenderContextAudioSource</c>).
/// </summary>
public sealed class RenderContextAudioSourceProvider : EffectProviderBase
{
    public const string ProviderTypeName = "RenderContextAudioSource";
    public const string SamplesKey = "Samples";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => false;
    public RenderContextAudioSourceProvider() => Name = "Render Context Audio Source";
    public override string TypeName => ProviderTypeName;
    public override EffectType TypeOfEffect => EffectType.FullDynamicValueProviderEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>();

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(SamplesKey, EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.FullDynamicValueProvider];
}

#endregion
