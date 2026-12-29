using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture
{
    /// <summary>
    /// Mixes the audio of the current clip (upper) with the accumulated audio of lower layers.
    /// </summary>
    public interface IAudioMixture : IEffect
    {
        IAudioSamples<float> Mix(IAudioSamples<float> upper, IAudioSamples<float> lower);

        bool IEffect.Enabled { get => false; set { } }
        int IEffect.RelativeWidth { get => -1; set { } }
        int IEffect.RelativeHeight { get => -1; set { } }
        int IEffect.Index { get => int.MaxValue; set { } }
        EffectType IEffect.TypeOfEffect => EffectType.AudioMixtureProvider;
    }

    public abstract class AudioMixtureProviderBase : EffectProviderBase
    {
        public const string UpperInputKey = MixtureProviderBase.UpperInputKey;
        public const string LowerInputKey = MixtureProviderBase.LowerInputKey;

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
            new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                [UpperInputKey] = Field(UpperInputKey, EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Mandatory, ""),
                [LowerInputKey] = Field(LowerInputKey, EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Mandatory, ""),
            };

        protected sealed override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.AudioSample, ""));
    }
}
