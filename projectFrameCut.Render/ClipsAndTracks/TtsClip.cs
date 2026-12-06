using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.ClipsAndTracks;

public sealed class TtsClip : SoundTrackToClipWrapper
{
    public const string SourceKey = "TtsSource";
    public const string TextKey = "TtsText";
    public const string DefaultSource = "WindowsTts";
    public const string ArgumentPrefix = "Source.";
    private const string ArgumentKeyPrefix = "__TtsSource_";

    public override string TypeName => nameof(TtsClip);
    public override bool NeedFilePath => false;
    [JsonIgnore] public string SourceId => ExtraData?.GetValueOrDefault(SourceKey)?.ToString() ?? DefaultSource;
    [JsonIgnore] public string Text => ExtraData?.GetValueOrDefault(TextKey)?.ToString() ?? "";

    private ITtsSource? source;
    private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor>? argumentFields;

    [JsonIgnore]
    public override IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields =>
        argumentFields ??= BuildArgumentFields();

    private ITtsSource? GetSource() => source ??=
        PluginManager.LoadedPlugins.GetValueOrDefault(InternalPluginBase.InternalPluginBaseID) is InternalPluginBase plugin
            && plugin.TtsSourceProvider.TryGetValue(SourceId, out var create) ? create() : null;

    public (ITtsSource Source, IReadOnlyDictionary<string, object> Arguments) GetSynthesisSettings()
    {
        var tts = GetSource() ?? throw new NotSupportedException($"TTS source '{SourceId}' is unavailable for clip {Id}.");
        return (tts, tts.Fields.ToDictionary(f => f.Id,
            f => tts.ReadArgument(f.Id, ExtraData?.GetValueOrDefault(ArgumentKeyPrefix + f.Id))));
    }

    private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> BuildArgumentFields()
    {
        var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(base.ArgumentFields);
        if (GetSource() is not { } tts) return fields;
        foreach (var f in tts.Fields)
        {
            string id = ArgumentPrefix + f.Id, key = ArgumentKeyPrefix + f.Id;
            fields.Add(id, new ClipArgumentFieldDescriptor
            {
                Id = id, FieldType = f.FieldType, TypeContract = f.TypeContract, DataFormat = f.DataFormat,
                DisplayName = f.DisplayName, LocalizedNameKey = f.LocalizedNameKey,
                DefaultValue = f.DefaultValue, MinValue = f.MinValue, MaxValue = f.MaxValue,
                PresetOptions = f.PresetOptions, Remarks = f.Remarks,
                ReadValue = c => tts.ReadArgument(f.Id, c.ExtraData?.GetValueOrDefault(key)),
                WriteValue = (c, value) => (c.ExtraData ??= new())[key] = tts.ReadArgument(f.Id, value),
            });
        }
        return fields;
    }

    private sealed class SynthesisCache
    {
        public readonly Lock Gate = new();
        public (string Source, string Text) Input;
        public IReadOnlyDictionary<string, object> Arguments = new Dictionary<string, object>();
        public IAudioSamples<float>? Speech;
    }

    private readonly SynthesisCache synthesis = new();

    [ThreadStatic] internal static (Guid Clip, int Offset, int Fps)? AudioWindow;

    public override void ReInit()
    {
        SoundTrack?.Dispose();
        ExtraData ??= new();
        ExtraData.TryAdd(SourceKey, DefaultSource);
        SoundTrack = SoundTrackMetadata.CreateLegacyTrack(this);
        ReInit(projectFrameCut.Drawing.Base.IPicture.PicturePixelMode.Float16Picture);
    }

    internal IAudioSamples<float> RenderSpeech(string text, IAudioSamples<float> layout, uint frame, CancellationToken token)
    {
        if (layout.SampleCount == 0 || string.IsNullOrWhiteSpace(text)) return layout;
        IAudioSamples<float> pcm;
        lock (synthesis.Gate)
        {
            token.ThrowIfCancellationRequested();
            var input = (Source: SourceId, Text: text);
            var (tts, arguments) = GetSynthesisSettings();
            if (synthesis.Speech is null || input != synthesis.Input || arguments.Count != synthesis.Arguments.Count
                || arguments.Any(p => !Equals(p.Value, synthesis.Arguments.GetValueOrDefault(p.Key))))
            {
                var result = Task.Run(() => tts.SynthesizeAsync(text, arguments, token), token).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (result.channelCount <= 0 || result.SamplePerSecond <= 0)
                    throw new InvalidDataException($"TTS source '{input.Source}' returned an invalid sample layout.");
                synthesis.Speech = result;
                synthesis.Input = input;
                synthesis.Arguments = arguments;
            }
            pcm = synthesis.Speech;
        }

        double fps = ExtraData?.GetValueOrDefault(ClipDraftDTO.ProjectFrameRateMetaKey) is { } value
            && double.TryParse(value.ToString(), out double rate) && rate > 0 ? rate : FrameTime > 0 ? 1d / FrameTime : 30;
        double offset = Math.Round(frame / fps * layout.SamplePerSecond) - Math.Round(StartFrame / fps * layout.SamplePerSecond);
        if (AudioWindow is { } window && window.Clip == Id)
        {
            fps = window.Fps;
            offset = window.Offset;
        }
        double ratio = SecondPerFrameRatio > 0 ? SecondPerFrameRatio : 1;
        double sourceStart = Math.Round(RelativeStartFrame / fps * pcm.SamplePerSecond);
        double step = pcm.SamplePerSecond / (layout.SamplePerSecond * ratio);
        double start = sourceStart + offset * step;
        if (SpeedVarianceProviderInstance is { } speed)
        {
            var map = SpeedVarianceStage.GetMap(speed, Duration, GetClipLength());
            uint localFrame = frame >= StartFrame ? frame - StartFrame : uint.MaxValue;
            if (localFrame >= map.Length) return layout;
            double frameStart = Math.Round(frame / fps * layout.SamplePerSecond);
            double frameOffset = frameStart - Math.Round(StartFrame / fps * layout.SamplePerSecond);
            double frameSamples = Math.Round(((double)frame + 1) / fps * layout.SamplePerSecond) - frameStart;
            double delta = map.GetSourceFrameStep(localFrame);
            step = delta * pcm.SamplePerSecond / fps / Math.Max(1, frameSamples);
            start = sourceStart + map.GetSourceFrame(localFrame) / fps * pcm.SamplePerSecond + (offset - frameOffset) * step;
            if (delta < 0) start += pcm.SamplePerSecond / fps - 1;
        }

        var channels = new float[layout.channelCount][];
        for (int c = 0; c < channels.Length; c++)
        {
            var source = pcm.GetSamples(Math.Min(c, pcm.channelCount - 1));
            var samples = channels[c] = new float[layout.SampleCount];
            for (int i = 0; i < samples.Length; i++)
            {
                double position = start + i * step;
                if (position < 0 || position >= source.Length) continue;
                int first = (int)position;
                float next = first + 1 < source.Length ? source[first + 1] : 0;
                samples[i] = source[first] + (next - source[first]) * (float)(position - first);
            }
        }
        return new FloatAudioSamples { Channels = channels, SampleCount = layout.SampleCount, SamplePerSecond = layout.SamplePerSecond };
    }
}
