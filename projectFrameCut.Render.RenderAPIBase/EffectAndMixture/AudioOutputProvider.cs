using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

/// <summary>Terminal provider of the Composition-stage audio graph.</summary>
public sealed class AudioOutputProvider : EffectProviderBase
{
    public const string ProviderTypeName = "AudioOutput";
    public const string AudioKey = "Audio";

    public AudioOutputProvider()
    {
        Name = "音频输出";
        Stage = EffectStage.Composition;
    }

    public override string TypeName => ProviderTypeName;
    public override string FromPlugin => "projectFrameCut.Render.Plugins.InternalPluginBase";
    public override EffectType TypeOfEffect => EffectType.NotSpecified;
    public override bool IsDeterministic => true;
    public override EffectTarget Target => EffectTarget.InternalUse | EffectTarget.IsNotVisibleInEffectEditor | EffectTarget.IsNotVisibleInNewEffectSelector;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Composition];
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [AudioKey] = Field(AudioKey, EffectArgumentFieldType.AudioSample, ""),
    };
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() => new Dictionary<string, EffectArgumentFieldDescriptor>();
    public override IEffect[] Build() => [];

    public static AudioOutputProvider Ensure(IDictionary<Guid, IEffectProvider> providers)
    {
        var mixer = providers.Values.LastOrDefault(p => p.Stage == EffectStage.Composition && p.TypeOfEffect == EffectType.AudioMixtureProvider);
        var output = providers.Values.OfType<AudioOutputProvider>().FirstOrDefault();
        if (output is null)
        {
            output = new AudioOutputProvider();
            providers.Add(output.Id, output);
        }
        bool valid = output.TryGetFieldBinding(AudioKey, out var source)
            && EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var sourceId, out var outputId)
            && providers.TryGetValue(sourceId, out var upstream)
            && upstream.Stage == EffectStage.Composition
            && upstream.TryGetOutputField(outputId, out var field)
            && field.FieldType.BaseType() == EffectArgumentFieldType.AudioSample;
        if (!valid && mixer is not null) output.SetFieldBinding(AudioKey, mixer.GetFinalOutputSourceId());
        return output;
    }
}
