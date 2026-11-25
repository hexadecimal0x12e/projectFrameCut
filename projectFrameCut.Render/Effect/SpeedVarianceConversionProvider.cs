using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

public sealed class CustomToSpeedVarianceProvider : CustomSpeedVarianceProvider
{
    public const string ConversionTypeName = "CustomToSpeedVariance";
    public override string TypeName => ConversionTypeName;
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.ValueProvider;
    protected override EffectArgumentFieldDescriptor DefineOutField() => Field("Speed", EffectArgumentFieldType.SpeedVariance, "");
    public CustomToSpeedVarianceProvider() => Name = "Custom to Speed Provider";
}

public sealed class SpeedVarianceToCustomProvider : EffectProviderBase, IMultipleOutputEffectProvider
{
    public const string ProviderTypeName = "SpeedVarianceToCustom";
    public const string SpeedKey = "Speed";
    public const string FrameKey = "Frame";
    public const string LengthKey = "Length";
    public override string TypeName => ProviderTypeName;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.ValueProvider;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.SpeedVariance];
    public override bool IsDeterministic => true;

    public SpeedVarianceToCustomProvider() => Name = "Speed Provider to Custom";

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [SpeedKey] = Field(SpeedKey, EffectArgumentFieldType.SpeedVariance | EffectArgumentFieldType.Mandatory
            | EffectArgumentFieldType.CanNotBeStatic | EffectArgumentFieldType.NotVisibleInEffectPanel, ""),
    };
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> OutFields => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [FrameKey] = Field(FrameKey, EffectArgumentFieldType.UnsignedInteger, "0"),
        [LengthKey] = Field(LengthKey, EffectArgumentFieldType.UnsignedInteger, "0"),
    };
    protected override EffectArgumentFieldDescriptor DefineOutField() => OutFields[FrameKey];

    internal static IReadOnlyDictionary<string, object?> Evaluate(Func<string, object?> read)
    {
        var speed = read(SpeedKey) as ISpeedVarianceProvider ?? throw new InvalidOperationException("A speed provider must be connected.");
        ValueProviderFrameContext.CancellationToken.ThrowIfCancellationRequested();
        uint frame = ReadSpeedUInt(ValueProviderFrameContext.SpeedFrameProviderId);
        uint length = ReadSpeedUInt(ValueProviderFrameContext.SpeedClipLengthProviderId);
        uint? sourceLength = ValueProviderFrameContext.Get(ValueProviderFrameContext.SpeedHasSourceLengthProviderId) is true
            ? ReadSpeedUInt(ValueProviderFrameContext.SpeedSourceLengthProviderId) : null;
        uint outputLength = ClipTiming.EffectiveDuration(length, speed, sourceLength);
        bool finished = frame >= outputLength;
        uint source = finished ? 0 : ClipTiming.SourceOffset(frame, length, speed, outputLength, sourceLength);
        if (!finished && sourceLength.HasValue && source >= sourceLength.Value)
            throw new InvalidOperationException($"Speed source frame {source} exceeds available source length {sourceLength}.");
        return new Dictionary<string, object?>
        {
            [FrameKey] = source,
            [LengthKey] = outputLength,
        };
    }

    private static uint ReadSpeedUInt(string key)
        => ClipTiming.RoundFrame(Convert.ToDouble(ValueProviderFrameContext.Get(key) ?? 0d));
}

public sealed class SpeedVarianceToCustomEffect : IMultipleOutputEffect
{
    public string TypeName => SpeedVarianceToCustomProvider.ProviderTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Speed Provider to Custom";
    public bool IsDeterministic => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public string? BindedEffectProvidingSystemID { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();
    public IEffect WithParameters(Dictionary<string, object> parameters) => new SpeedVarianceToCustomEffect { Parameters = parameters };
    public IReadOnlyDictionary<string, object?> ComputeOutputs(EffectExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        return SpeedVarianceToCustomProvider.Evaluate(key => context.Parameters.GetValueOrDefault(key));
    }
}

internal static class SpeedVarianceBindings
{
    public static bool IsConversion(IEffectProvider p) => p is CustomToSpeedVarianceProvider or SpeedVarianceToCustomProvider;
    public static bool IsSpeed(IEffectProvider p) => p.TypeOfEffect == EffectType.SpeedVarianceProvider;
    public static bool IsConsumed(IEffectProvider p, IReadOnlyDictionary<Guid, IEffectProvider> providers) => IsSpeed(p)
        && providers.Values.Where(c => c.Enabled).Any(c => c.EnumerateFieldBindings().Any(b =>
            EffectProviderOutputExtensions.TryParseOutputSourceId(b.Value, out var id, out var output)
            && id == p.Id && p.TryGetOutputField(output, out var field) && field.FieldType.BaseType() == EffectArgumentFieldType.SpeedVariance));
}
