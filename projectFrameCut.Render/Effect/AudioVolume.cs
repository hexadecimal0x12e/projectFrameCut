using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

public sealed class AudioVolumeEffect : IAudioNormalEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "AudioVolume";
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public float Volume { get; init; } = 1f;
    public Dictionary<string, object> Parameters { get; set; } = new();
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
    public string TypeName => "AudioVolume";
    public bool IsReorderable => true;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string Id { get; set; } = string.Empty;

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new AudioVolumeEffect { Parameters = parameters, Volume = Volume };

    public IAudioSamples Process(IAudioSamples input)
    {
        ArgumentNullException.ThrowIfNull(input);
        float volume = DynamicParam.Resolve(Parameters.GetValueOrDefault("Volume"), Volume);
        if (!float.IsFinite(volume) || volume < 0) volume = 0;
        if (volume == 1f) return input;

        var channels = new float[input.channelCount][];
        for (int c = 0; c < channels.Length; c++)
        {
            var source = Samples(input, c);
            var target = channels[c] = new float[input.SampleCount];
            for (int i = 0; i < target.Length; i++) target[i] = source[i] * volume;
        }
        return new FloatAudioSamples
        {
            Channels = channels,
            SampleCount = input.SampleCount,
            SamplePerSecond = input.SamplePerSecond,
        };
    }

    private static float[] Samples(IAudioSamples input, int channel) => input is IAudioSamples<float> samples
        ? samples.GetSamples(channel) : input.GetSamples(channel).Select(Convert.ToSingle).ToArray();
}

public sealed class AudioVolumeEffectProvider : EffectProviderBase
{
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;

    public AudioVolumeEffectProvider()
    {
        Name = "AudioVolume";
        SetField("Volume", 1f);
    }

    public override string TypeName => "AudioVolume";
    public override EffectType TypeOfEffect => EffectType.AudioNormalEffect;
    public override EffectTarget Target => EffectTarget.Audio;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields()
    {
        return [Field("Volume", EffectArgumentFieldType.Numeric, "1", min: "0", max: "2")];
    }
}
