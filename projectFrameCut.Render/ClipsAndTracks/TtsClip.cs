using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.ClipsAndTracks;

public sealed class TtsClip : SoundTrackToClipWrapper, IJsonOnDeserialized, IJsonOnSerializing
{
    public const string SourceKey = "TtsSource";
    public const string TimbreKey = "TtsTimbre";
    public const string PluginKey = "TtsPlugin";
    public const string TextKey = "TtsText";
    public const string DefaultSource = "WindowsTts";
    public const string ArgumentPrefix = "Source.";
    private const string ArgumentKeyPrefix = "__TtsSource_";
    private const string LegacyVoiceArgumentKey = "__TtsSource_Voice";
    private const string LegacyDefaultVoice = "default";

    public override string TypeName => nameof(TtsClip);
    public override bool NeedFilePath => false;

    [JsonPropertyName(SourceKey)]
    public string? ProviderTypeName { get; set; }

    [JsonPropertyName(TimbreKey)]
    public string? TimbreIdentifier { get; set; }

    [JsonPropertyName(PluginKey)]
    public string? ProviderPlugin { get; set; }

    [JsonIgnore]
    public string SourceId => ResolveProviderTypeName() ?? DefaultSource;

    [JsonIgnore]
    public string EffectiveTimbreIdentifier => ResolveTimbreIdentifier() ?? string.Empty;

    [JsonIgnore]
    public string Text => ExtraData?.GetValueOrDefault(TextKey)?.ToString() ?? "";

    private ITtsSource? source;
    private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor>? argumentFields;

    [JsonIgnore]
    public ITtsSource? TtsSource
    {
        get => source;
        set
        {
            source = value;
            argumentFields = null;
            if (value is not null && !string.IsNullOrWhiteSpace(value.TimbreIdentifier))
            {
                TimbreIdentifier = value.TimbreIdentifier;
                if (ExtraData is not null) ExtraData[TimbreKey] = value.TimbreIdentifier;
            }
        }
    }

    [JsonIgnore]
    public override IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields =>
        argumentFields ??= BuildArgumentFields();

    void IJsonOnSerializing.OnSerializing()
    {
        SyncMetadataFromState();
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        InitializeTtsSource();
    }

    private string? ResolveProviderTypeName()
    {
        if (!string.IsNullOrWhiteSpace(ProviderTypeName)) return ProviderTypeName;
        var fromExtra = ExtraData?.GetValueOrDefault(SourceKey)?.ToString();
        return string.IsNullOrWhiteSpace(fromExtra) ? null : fromExtra;
    }

    private string? ResolveProviderPlugin()
    {
        if (!string.IsNullOrWhiteSpace(ProviderPlugin)) return ProviderPlugin;
        var fromExtra = ExtraData?.GetValueOrDefault(PluginKey)?.ToString();
        return string.IsNullOrWhiteSpace(fromExtra) ? null : fromExtra;
    }

    private string? ResolveTimbreIdentifier()
    {
        if (!string.IsNullOrWhiteSpace(TimbreIdentifier)) return TimbreIdentifier;
        var fromExtra = ExtraData?.GetValueOrDefault(TimbreKey)?.ToString();
        if (!string.IsNullOrWhiteSpace(fromExtra)) return fromExtra;
        if (!string.IsNullOrWhiteSpace(source?.TimbreIdentifier)) return source.TimbreIdentifier;

        // Backward compatibility for legacy clips that stored voice selection in __TtsSource_Voice.
        var legacyVoice = ExtraData?.GetValueOrDefault(LegacyVoiceArgumentKey)?.ToString();
        if (!string.IsNullOrWhiteSpace(legacyVoice)
            && !string.Equals(legacyVoice, LegacyDefaultVoice, StringComparison.OrdinalIgnoreCase))
            return legacyVoice;

        return null;
    }

    private void SyncMetadataFromState()
    {
        string? provider = ResolveProviderTypeName();
        string? timbre = ResolveTimbreIdentifier();
        string? plugin = ResolveProviderPlugin();

        if (!string.IsNullOrWhiteSpace(provider)) ProviderTypeName = provider;
        if (!string.IsNullOrWhiteSpace(timbre)) TimbreIdentifier = timbre;
        if (!string.IsNullOrWhiteSpace(plugin)) ProviderPlugin = plugin;

        if (ExtraData is null) return;
        if (!string.IsNullOrWhiteSpace(ProviderTypeName)) ExtraData[SourceKey] = ProviderTypeName;
        if (!string.IsNullOrWhiteSpace(TimbreIdentifier)) ExtraData[TimbreKey] = TimbreIdentifier;
        if (!string.IsNullOrWhiteSpace(ProviderPlugin)) ExtraData[PluginKey] = ProviderPlugin;
    }

    public ITtsSource? InitializeTtsSource()
    {
        string? timbre = ResolveTimbreIdentifier();
        string? provider = ResolveProviderTypeName();
        string? plugin = ResolveProviderPlugin();

        if (source is not null
            && (string.IsNullOrWhiteSpace(timbre)
                || string.Equals(source.TimbreIdentifier, timbre, StringComparison.Ordinal)))
        {
            SyncMetadataFromState();
            return source;
        }

        string? lookupProvider = provider ?? (string.IsNullOrWhiteSpace(timbre) ? DefaultSource : null);
        if (PluginManager.TryFindTtsTimbre(timbre, lookupProvider, plugin) is { Factory: not null } entry)
        {
            var created = entry.Factory();
            created?.Initialize();
            source = created;
            argumentFields = null;
            if (created is not null)
            {
                TimbreIdentifier = created.TimbreIdentifier;
                ProviderTypeName = entry.ProviderTypeName;
                ProviderPlugin = entry.PluginId;
                SyncMetadataFromState();
            }
            return source;
        }

        source = null;
        argumentFields = null;
        SyncMetadataFromState();
        return null;
    }

    private ITtsSource? GetSource() => source ?? InitializeTtsSource();

    public (ITtsSource Source, IReadOnlyDictionary<string, object> Arguments) GetSynthesisSettings()
    {
        var tts = GetSource()
            ?? throw new NotSupportedException(
                $"TTS timbre '{EffectiveTimbreIdentifier}' (provider '{SourceId}') is unavailable for clip {Id}.");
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
        public (string Source, string Timbre, string Text) Input;
        public IReadOnlyDictionary<string, object> Arguments = new Dictionary<string, object>();
        public IAudioSamples<float>? Speech;
    }

    private readonly SynthesisCache synthesis = new();

    [ThreadStatic] internal static (Guid Clip, int Offset, int Fps)? AudioWindow;

    public override void ReInit()
    {
        SoundTrack?.Dispose();
        ExtraData ??= new();
        InitializeTtsSource();
        ExtraData.TryAdd(SourceKey, SourceId);
        if (!string.IsNullOrWhiteSpace(EffectiveTimbreIdentifier))
            ExtraData[TimbreKey] = EffectiveTimbreIdentifier;
        if (!string.IsNullOrWhiteSpace(ProviderPlugin))
            ExtraData[PluginKey] = ProviderPlugin;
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
            var (tts, arguments) = GetSynthesisSettings();
            var input = (Source: SourceId, Timbre: tts.TimbreIdentifier, Text: text);
            if (synthesis.Speech is null || input != synthesis.Input || arguments.Count != synthesis.Arguments.Count
                || arguments.Any(p => !Equals(p.Value, synthesis.Arguments.GetValueOrDefault(p.Key))))
            {
                var result = Task.Run(() => tts.SynthesizeAsync(text, arguments, token), token).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (result.channelCount <= 0 || result.SamplePerSecond <= 0)
                    throw new InvalidDataException($"TTS source '{input.Source}/{input.Timbre}' returned an invalid sample layout.");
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
