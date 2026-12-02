using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

public sealed class CustomToSpeedVarianceProvider : EffectProviderBase
{
    public const string ConversionTypeName = "CustomToSpeedVariance";
    public const string FrameKey = "Frame";
    public const string DurationKey = "Duration";
    public const string SpeedKey = "Speed";
    public override string TypeName => ConversionTypeName;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.ValueProvider;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.SpeedVariance];
    public override bool IsDeterministic => true;

    public CustomToSpeedVarianceProvider() => Name = ConversionTypeName;

    private const EffectArgumentFieldType RequiredConnection = EffectArgumentFieldType.Mandatory
        | EffectArgumentFieldType.CanNotBeStatic | EffectArgumentFieldType.NotVisibleInEffectPanel;
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [FrameKey] = Field(FrameKey, EffectArgumentFieldType.Numeric | RequiredConnection, "")
            with { LocalizedNameKey = "Effect_CustomToSpeedVariance_SourceFrame" },
        [DurationKey] = Field(DurationKey, EffectArgumentFieldType.UnsignedInteger | RequiredConnection, "", max: "2147483647")
            with { LocalizedNameKey = "Effect_SpeedVarianceToCustom_OutputLength" },
    };
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    protected override EffectArgumentFieldDescriptor DefineOutField() => Field(SpeedKey, EffectArgumentFieldType.SpeedVariance, "");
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

    public SpeedVarianceToCustomProvider() => Name = ProviderTypeName;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [SpeedKey] = Field(SpeedKey, EffectArgumentFieldType.SpeedVariance | EffectArgumentFieldType.Mandatory
            | EffectArgumentFieldType.CanNotBeStatic | EffectArgumentFieldType.NotVisibleInEffectPanel, ""),
    };
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> OutFields => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [FrameKey] = Field(FrameKey, EffectArgumentFieldType.UnsignedInteger, "0")
            with { LocalizedNameKey = "Effect_SpeedVarianceToCustom_SourceFrame" },
        [LengthKey] = Field(LengthKey, EffectArgumentFieldType.UnsignedInteger, "0")
            with { LocalizedNameKey = "Effect_SpeedVarianceToCustom_OutputLength" },
    };
    protected override EffectArgumentFieldDescriptor DefineOutField() => OutFields[FrameKey];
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
        var query = ValueProviderFrameContext.CurrentSpeedFrame
            ?? throw new InvalidOperationException("A speed query is required to evaluate the mapping.");
        var speed = context.Parameters.GetValueOrDefault(SpeedVarianceToCustomProvider.SpeedKey) as ISpeedVarianceProvider
            ?? throw new InvalidOperationException("A speed provider must be connected.");
        uint sourceFrame = query.Frame;
        uint length = query.Length;
        // The stage input supplies the query before the graph computes a source offset.
        if (speed is not SpeedVarianceStage.InputProvider)
        {
            var map = SpeedVarianceStage.GetMap(speed, query.Length, query.SourceLength);
            length = map.Length;
            sourceFrame = query.Frame < length ? map.GetSourceFrame(query.Frame) : 0;
            if (query.Frame < length && query.SourceLength is { } available && sourceFrame >= available)
                throw new InvalidOperationException($"Speed source frame {sourceFrame} exceeds available source length {available}.");
        }
        return new Dictionary<string, object?>
        {
            [SpeedVarianceToCustomProvider.FrameKey] = sourceFrame,
            [SpeedVarianceToCustomProvider.LengthKey] = length,
        };
    }
}

internal sealed class CustomToSpeedVarianceEffect : IDirectSpeedVarianceProvider
{
    private Func<SpeedVarianceQuery, string, uint>? read;
    [ThreadStatic] private static HashSet<CustomToSpeedVarianceEffect>? activeQueries;

    public string TypeName => CustomToSpeedVarianceProvider.ConversionTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = CustomToSpeedVarianceProvider.ConversionTypeName;
    public string? BindedEffectProvidingSystemID { get; set; }
    public bool IsDeterministic => true;
    public Dictionary<string, object> Parameters { get; init; } = [];
    public void Initialize() { }
    public IEffect WithParameters(Dictionary<string, object> parameters) => new CustomToSpeedVarianceEffect { Parameters = parameters };
    public uint GetTargetFrame(uint sourceFrame) => throw new NotSupportedException("The conversion requires a clip length.");
    public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
        => GetFrameMap(length, sourceLength).GetSourceFrame(sourceFrame);
    public uint GetEffectiveLength(uint length) => GetEffectiveLength(length, null);
    public uint GetEffectiveLength(uint length, uint? sourceLength) => Read(new(0, length, sourceLength, ValueProviderFrameContext.CancellationToken),
        CustomToSpeedVarianceProvider.DurationKey);

    public SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength)
        => new(GetEffectiveLength(length, sourceLength), frame => Read(
            new(frame, length, sourceLength, ValueProviderFrameContext.CancellationToken), CustomToSpeedVarianceProvider.FrameKey));

    internal void Bind(EffectProviderTypeState state, Func<SpeedVarianceQuery, string?, object?> evaluate)
    {
        // Resolve the captured inputs in the graph at the time the mapping is queried.
        read = (query, field) =>
        {
            var binding = state.Bindings.GetValueOrDefault(field);
            if (string.IsNullOrEmpty(binding) || binding == IEffectProvider.NoConnectionGUID.ToString())
                throw new InvalidOperationException($"Speed input {field} must be connected.");
            var value = evaluate(query, binding)
                ?? throw new InvalidOperationException($"Missing speed input {field} at frame {query.Frame}.");
            uint result = ClipTiming.RoundFrame(value switch
            {
                Half half => (double)half,
                Int128 i => (double)i,
                UInt128 i => (double)i,
                _ => Convert.ToDouble(value),
            });
            if (field == CustomToSpeedVarianceProvider.FrameKey && query.SourceLength is { } available && result >= available)
                throw new InvalidOperationException($"Speed source frame {result} at timeline frame {query.Frame} exceeds available source length {available}.");
            if (field == CustomToSpeedVarianceProvider.DurationKey && result > int.MaxValue)
                throw new InvalidOperationException($"Speed duration {result} exceeds {int.MaxValue} frames.");
            return result;
        };
    }

    private uint Read(SpeedVarianceQuery query, string field)
    {
        query.Token.ThrowIfCancellationRequested();
        var active = activeQueries ??= [];
        try
        {
            if (!active.Add(this)) throw new InvalidOperationException("A speed mapping depends on itself.");
            try
            {
                uint result = (read ?? throw new InvalidOperationException("The converter requires a speed graph."))(query, field);
                if (ValueProviderFrameContext.NodeObserver is { } observer)
                {
                    using var scope = ValueProviderFrameContext.PushSpeedFrame(query.Frame, query.Length, query.SourceLength, query.Token);
                    observer(this, this);
                }
                return result;
            }
            finally { active.Remove(this); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (EffectProviderFailure.Read(ex).ProviderId is null)
            {
                if (Guid.TryParse(BindedEffectProvidingSystemID, out var id)) EffectProviderFailure.Attach(ex, id, field);
                Logger.Log(ex, $"Evaluate speed input {BindedEffectProvidingSystemID}/{field}", this);
            }
            throw;
        }
    }
}
