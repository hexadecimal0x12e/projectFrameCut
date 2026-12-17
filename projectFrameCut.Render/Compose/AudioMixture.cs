using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Compose
{
    /// <summary>Default audio mixer: adds the upper clip onto the lower mix with hard clipping.</summary>
    public sealed class AudioMixture : IAudioMixture
    {
        public string TypeName => "AudioMixture";
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public string Id { get; set; } = "AudioMixture";
        public string Name { get; set; } = "Audio Mixture";
        public bool IsDeterministic => true;
        public bool IsReorderable => false;
        public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
        public string? BindedEffectProvidingSystemID { get; set; }
        public Dictionary<string, object> Parameters { get; set; } = new();
        public IEffect WithParameters(Dictionary<string, object> parameters) => new AudioMixture { Parameters = parameters };

        public IAudioSamples<float> Mix(IAudioSamples<float> upper, IAudioSamples<float> lower)
        {
            if (upper.SampleCount != lower.SampleCount || upper.SamplePerSecond != lower.SamplePerSecond || upper.channelCount != lower.channelCount)
                throw new InvalidOperationException("Audio mixture inputs must share the same sample layout.");
            var channels = new float[lower.channelCount][];
            for (int c = 0; c < channels.Length; c++)
            {
                var top = upper.GetSamples(c);
                var bottom = lower.GetSamples(c);
                var output = channels[c] = new float[lower.SampleCount];
                for (int i = 0; i < output.Length; i++)
                    output[i] = Math.Clamp(bottom[i] + top[i], -1f, 1f);
            }
            return new FloatAudioSamples { Channels = channels, SampleCount = lower.SampleCount, SamplePerSecond = lower.SamplePerSecond };
        }
    }

    public class AudioMixtureProvider : AudioMixtureProviderBase
    {
        public AudioMixtureProvider()
        {
            Name = "Audio Mixture";
            Stage = EffectStage.Composition;
        }

        public override string TypeName => "AudioMixture";
        public override EffectType TypeOfEffect => EffectType.AudioMixtureProvider;
        public override EffectTarget Target => EffectTarget.Audio | EffectTarget.AudioMixture;
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Composition];
        public override bool IsDeterministic => true;
        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    }
}
