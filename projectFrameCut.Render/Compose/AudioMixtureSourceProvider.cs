using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Compose;

public sealed class AudioMixtureSourceProvider(bool isUnder) : IEffectProvider
{
    public const string SelfTypeName = "__AudioSelf__";
    public const string UnderTypeName = "__AudioUnder__";
    public bool IsUnder => isUnder;
    public bool IsDeterministic => true;
    public string TypeName => isUnder ? UnderTypeName : SelfTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public EffectTarget Target => EffectTarget.ValueProvider | EffectTarget.InternalUse | EffectTarget.IsNotVisibleInNewEffectSelector;
    public IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Composition];
    public EffectStage Stage
    {
        get => EffectStage.Composition;
        set { if (value != EffectStage.Composition) throw new ArgumentOutOfRangeException(nameof(value)); }
    }
    public bool Enabled { get; set; } = true;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = isUnder ? "下层混音" : "源混音";
    public Dictionary<string, string> AnchorsBindingState { get; set; } = new();
    public Dictionary<string, object> MetaData { get; set; } = new();
    public Dictionary<string, IEffectArgumentField> Fields { get; set; } = new();
    public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> InFields => new Dictionary<string, EffectArgumentFieldDescriptor>();
    public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> OutFields => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [EffectProviderAnchorExtensions.OutputKey] = new()
        {
            Id = EffectProviderAnchorExtensions.OutputKey, FieldType = EffectArgumentFieldType.AudioSample,
        },
    };
    public IEffect[] Build() => [];
    public IEffect RestoreInstance(EffectImplementType implementType, Dictionary<string, object>? parameters = null) =>
        throw new NotSupportedException("Audio mixture sources are supplied by the composer.");
}

public static class AudioMixtureBindings
{
    public static void EnsureSources(IDictionary<Guid, IEffectProvider> providers, bool addDefault = false)
    {
        var self = providers.Values.OfType<AudioMixtureSourceProvider>().FirstOrDefault(p => !p.IsUnder);
        var under = providers.Values.OfType<AudioMixtureSourceProvider>().FirstOrDefault(p => p.IsUnder);
        if (self is null)
        {
            self = new(false);
            providers[self.Id] = self;
        }
        if (under is null)
        {
            under = new(true);
            providers[under.Id] = under;
        }
        if (addDefault && !providers.Values.Any(p => p.TypeOfEffect == EffectType.AudioMixtureProvider))
        {
            var mixer = new AudioMixtureProvider();
            providers[mixer.Id] = mixer;
        }
        var mixers = providers.Values.Where(p => p.TypeOfEffect == EffectType.AudioMixtureProvider).ToArray();
        bool Valid(string? source, bool isUnder)
        {
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _)
                || !providers.TryGetValue(id, out var sourceProvider)) return false;
            if (sourceProvider is AudioMixtureSourceProvider sourceAudio) return sourceAudio.IsUnder == isUnder;
            return sourceProvider.Stage == EffectStage.Composition && sourceProvider is not AudioOutputProvider
                && sourceProvider.GetOutputFields().Values.Any(f => f.FieldType.BaseType() == EffectArgumentFieldType.AudioSample);
        }
        foreach (var mixer in mixers)
        {
            // 上/下层输入允许接入 Audio effect 等任意音频节点；绑定失效时再回退到默认来源。
            if (!mixer.TryGetFieldBinding(AudioMixtureProviderBase.UpperInputKey, out var upper) || !Valid(upper, false))
                mixer.SetFieldBinding(AudioMixtureProviderBase.UpperInputKey, self.Id.ToString());
            if (!mixer.TryGetFieldBinding(AudioMixtureProviderBase.LowerInputKey, out var lower) || !Valid(lower, true))
                mixer.SetFieldBinding(AudioMixtureProviderBase.LowerInputKey, under.Id.ToString());
            if (mixer.IsFinalOutputSource()) mixer.SetFinalOutputSource(false);
        }
    }
}
