using System.Collections.Concurrent;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

internal sealed class InlineValueGraph(IReadOnlyDictionary<Guid, IEffectProvider> providers, EffectFieldTypeResolution? resolvedTypes = null)
{
    public bool IsDeterministic => providers.Values.All(p => !p.Enabled || p.IsDeterministic) && Effects.All(e => e.IsDeterministic);
    public EffectFieldTypeResolution Types { get; } = resolvedTypes ?? new(providers);
    private sealed record Node(IEffectProvider Provider, Dictionary<string, IEffectArgumentField> Fields,
        Dictionary<string, string> Bindings, IEffect[] Effects, bool Enabled)
    {
        public string IdString { get; init; } = "";
        public (string Key, IEffectArgumentField Field)[] OrderedFields { get; init; } = [];
        public Dictionary<string, EffectArgumentFieldType> EffectInputTypes { get; init; } = [];
        public string MainOutputId { get; init; } = "";
        public IReadOnlyDictionary<string, object?>? InactiveOutputs { get; init; }
    }
    private readonly Dictionary<Guid, Node> nodes = new();
    private readonly ConcurrentDictionary<string, (bool Parsed, Guid ProviderId, string? OutputId)> sourceTargets = new(StringComparer.Ordinal);
    private readonly HashSet<IEffect> initialized = new(ReferenceEqualityComparer.Instance);

    private bool TryParseSource(string source, out Guid providerId, out string? outputId)
    {
        if (!sourceTargets.TryGetValue(source, out var target))
        {
            target = EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var parsedId, out var parsedOutput)
                ? (true, parsedId, parsedOutput) : (false, Guid.Empty, null);
            sourceTargets.TryAdd(source, target);
        }
        providerId = target.ProviderId;
        outputId = target.OutputId;
        return target.Parsed;
    }
    private readonly Lock sync = new();
    private int activeCalls;
    private bool disposed;
    private Action? release;
    private int owners;
    public IEnumerable<IEffect> Effects => nodes.Values.SelectMany(n => n.Effects);
    public IEffect[]? FindEffects(Guid id) => nodes.GetValueOrDefault(id)?.Effects;
    public bool Contains(Guid id) => nodes.ContainsKey(id);
    public void AddOwner()
    {
        lock (sync) owners++;
    }

    public IEffect[] GetEffects(Guid id)
    {
        if (!nodes.TryGetValue(id, out var node))
        {
            var provider = providers[id];
            provider.ValidateOutputFields();
            var effects = provider.Enabled ? EffectBindingHelper.BuildProviderEffects(provider, Types) : [];
            foreach (var effect in effects) effect.BindedEffectProvidingSystemID = provider.Id.ToString();
            try
            {
                if (provider.Enabled) DynamicEffectBindings.ValidateMultipleOutputEffects(provider, effects);
            }
            catch
            {
                foreach (var effect in effects.OfType<IDisposable>()) effect.Dispose();
                throw;
            }
            node = CreateNode(provider, effects);
            nodes[id] = node;
            foreach (var dependency in provider.AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key))
                .Select(p => EffectProviderOutputExtensions.TryParseOutputSourceId(p.Value, out var id, out _) ? id : Guid.Empty)
                .Where(providers.ContainsKey).Distinct()) GetEffects(dependency);
        }
        return node.Effects;
    }

    private Node CreateNode(IEffectProvider provider, IEffect[] effects)
    {
        var fields = DynamicEffectBindings.InputFields(provider);
        var bindings = new Dictionary<string, string>(provider.AnchorsBindingState);
        var orderedFields = new (string Key, IEffectArgumentField Field)[fields.Count];
        int index = 0;
        if (fields.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var inputField))
            orderedFields[index++] = (EffectProviderAnchorExtensions.InputKey, inputField);
        foreach (var (key, field) in fields)
            if (key != EffectProviderAnchorExtensions.InputKey) orderedFields[index++] = (key, field);
        var inputTypes = new Dictionary<string, EffectArgumentFieldType>(fields.Count);
        foreach (var key in fields.Keys) inputTypes[key] = Types.GetInputType(provider, key);
        foreach (var key in fields.Keys)
            if (bindings.TryGetValue(key, out var binding)) inputTypes[binding] = Types.GetInputType(provider, key);
        foreach (var binding in bindings.Values)
            if (!string.IsNullOrEmpty(binding)) TryParseSource(binding, out _, out _);
        Types.TryGetOutputField(provider, null, out var mainField);
        return new Node(provider, fields, bindings, effects, provider.Enabled)
        {
            IdString = provider.Id.ToString(),
            OrderedFields = orderedFields,
            EffectInputTypes = inputTypes,
            MainOutputId = mainField?.Id ?? "",
            InactiveOutputs = provider.HasNamedOutputs()
                ? provider.OutFields.Keys.ToDictionary(key => key, _ => (object?)EffectBranchState.Inactive) : null,
        };
    }

    public void InitializeEffect(IEffect effect)
    {
        lock (initialized)
        {
            if (initialized.Contains(effect)) return;
            effect.Initialize();
            initialized.Add(effect);
        }
    }

    public IEffectArgumentField CreateField(string source, string fieldId, EffectArgumentFieldDescriptor output, object? fallback)
        => new ValueField(this, source, fieldId, output, fallback);

    public void ReleaseWhenIdle(Action releaseEffects)
    {
        lock (sync)
        {
            if (disposed) return;
            release += releaseEffects;
            if (--owners > 0) return;
            disposed = true;
            if (activeCalls > 0) return;
        }
        release?.Invoke();
    }

    public object? GetValue(string source)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeCalls++;
        }
        try { return Resolve(source); }
        finally
        {
            Action? releaseEffects = null;
            lock (sync)
                if (--activeCalls == 0 && disposed)
                {
                    releaseEffects = release;
                    release = null;
                }
            releaseEffects?.Invoke();
        }
    }

    private object? Resolve(string source)
    {
        if (ClipArgumentBinding.TryReadOutput(ValueProviderFrameContext.CurrentClip, ValueProviderFrameContext.CurrentFrameIndex, source, out var parameter))
            return parameter;
        if (ValueProviderFrameContext.IsBuiltInSource(source))
            return ValueProviderFrameContext.Get(source);
        if (!TryParseSource(source, out var id, out var outputId)
            || !nodes.TryGetValue(id, out var node) || !Types.TryGetOutputField(node.Provider, outputId, out var output)) return null;
        if (node.Provider is ConditionComputeNodeEffectProvider
            && output.Id != (ReadCondition(node, ConditionComputeNodeEffectProvider.ConditionKey)
                ? ConditionComputeNodeEffectProvider.TrueOutputKey : ConditionComputeNodeEffectProvider.FalseOutputKey))
            return EffectBranchState.Inactive;
        return ValueProviderFrameContext.GetOrCompute(node, () => Compute(node)).GetValueOrDefault(output.Id);
    }

    private object? ReadInput(Node node, string key)
    {
        if (!node.Fields.TryGetValue(key, out var field)) return null;
        object? fallback = field switch
        {
            StaticEffectArgumentField f => f.Value,
            DynamicEffectParamField f => f.StaticFallbackValue,
            _ => EffectFieldTypes.DefaultValue(field),
        };
        return node.Bindings.TryGetValue(key, out var binding) ? Resolve(binding) ?? fallback : fallback;
    }

    private bool ReadCondition(Node node, string key) => EffectParamConvert.TryConvertToBool(ReadInput(node, key), out var condition)
        ? condition : throw new InvalidOperationException($"Input '{key}' on provider {node.Provider.Id} must be boolean.");

    private IReadOnlyDictionary<string, object?> Compute(Node node)
    {
        if (!node.Enabled) return new Dictionary<string, object?>();
        uint frame = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f);
        float progress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f);
        if (node.Provider is IClipValueEndpointProvider { IsExport: false } input)
            return new Dictionary<string, object?>
            {
                [input.GetSingleOutputField()!.Id] = (ClipValueFrameContext.Current
                    ?? throw new ClipValueBindingException($"Endpoint {input.Id} requires a frame context.")).Read(frame, input),
            };
        var parameters = new Dictionary<string, object?>();
        var values = new Dictionary<string, object?>();
        var pictures = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        try
        {
            string? selected = node.Provider is IfConditionNodeEffectProvider
                ? ReadCondition(node, IfConditionNodeEffectProvider.ConditionKey) ? "TrueValue" : "FalseValue" : null;
            foreach (var (key, field) in node.OrderedFields)
            {
                if (selected is not null && key is "TrueValue" or "FalseValue" && key != selected) continue;
                if (node.Provider is IsUpstreamAvailableOrDefaultEffectProvider && key == "DefaultValue"
                    && parameters.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey) is not null) continue;
                string? binding = node.Bindings.GetValueOrDefault(key);
                object? inputValue = node.Provider is IsUpstreamAvailableOrDefaultEffectProvider
                    && key == EffectProviderAnchorExtensions.InputKey
                    ? binding is null ? null : Resolve(binding) : ReadInput(node, key);
                if (ReferenceEquals(inputValue, EffectBranchState.Inactive))
                {
                    if (node.Provider is IsUpstreamAvailableOrDefaultEffectProvider && key == EffectProviderAnchorExtensions.InputKey)
                        inputValue = null;
                    else return node.InactiveOutputs
                        ?? node.Provider.GetOutputFields().Keys.ToDictionary(k => k, _ => (object?)EffectBranchState.Inactive);
                }
                parameters[key] = node.Provider is AdvancedMathEffectProvider && (key is "A" or "B" or "C")
                    || node.Provider is LinearRangeFunctionNodeEffectProvider && key == LinearRangeFunctionNodeEffectProvider.InputKey
                    ? inputValue : EffectFieldTypes.ConvertInput(field.FieldType, inputValue, false);
                if (parameters[key] is null && field.FieldType.HasFlag(EffectArgumentFieldType.Mandatory)
                    || !EffectFieldTypes.Accepts(Types.GetInputType(node.Provider, key), parameters[key], Types.GetInputContract(node.Provider, key)))
                    throw new InvalidOperationException($"Invalid input '{key}' on provider {node.Provider.Id}.");
                if (binding is not null) values[binding] = parameters[key];
            }
            using var scope = ValueProviderFrameContext.PushValues(values);
            var inputTypes = node.EffectInputTypes;
            object? value = parameters.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey);
            for (int effectIndex = 0; effectIndex < node.Effects.Length; effectIndex++)
            {
                var effect = node.Effects[effectIndex];
                float nodeProgress = progress;
                if (effect is IContinuousEffect { IsScoped: true } continuous && (frame < continuous.StartPoint || frame >= continuous.EndPoint))
                {
                    if (effect is IMultipleOutputEffect) return new Dictionary<string, object?>();
                    continue;
                }
                if (effect is IContinuousEffect { IsScoped: true } scoped)
                    nodeProgress = Math.Clamp(((float)frame - scoped.StartPoint) / (scoped.EndPoint - scoped.StartPoint), 0, 1);
                InitializeEffect(effect);
                var context = new EffectExecutionContext
                {
                    Input = value, Parameters = parameters, FrameIndex = frame, Progress = nodeProgress, ClipProgress = progress,
                    InputTypes = inputTypes, OutputTypes = node.Provider.OutFields.Keys.ToDictionary(k => k, k => Types.GetOutputType(node.Provider, k), StringComparer.Ordinal), OutputContracts = node.Provider.OutFields.Keys.ToDictionary(k => k, k => Types.GetOutputContract(node.Provider, k), StringComparer.Ordinal), Clip = ValueProviderFrameContext.CurrentClip,
                    CancellationToken = ValueProviderFrameContext.CancellationToken,
                };
                if (effect is IMultipleOutputEffect || node.Provider.HasNamedOutputs() && effect is IFullDynamicValueProviderEffect)
                {
                    var outputs = (FrameHashContext.Current is { } hashes
                        ? hashes.ComputeEffect(effect, context, () => EffectPictureProcessing.Compute(effect, context, values), node.Provider.IsDeterministic, node.Provider, effectIndex)
                        : EffectPictureProcessing.Compute(effect, context, values)) as IReadOnlyDictionary<string, object?>
                        ?? throw new InvalidOperationException($"Provider {node.Provider.Id} returned no output map.");
                    foreach (var output in outputs.Values)
                        if (output is IPicture picture) pictures.Add(picture);
                    DynamicEffectBindings.ValidateOutputValues(node.Provider, outputs, Types, frame);
                    ValueProviderFrameContext.NodeObserver?.Invoke(effect, outputs);
                    return outputs;
                }
                value = FrameHashContext.Current is { } frameHashes
                    ? frameHashes.ComputeEffect(effect, context, () => EffectPictureProcessing.Compute(effect, context, values), node.Provider.IsDeterministic, node.Provider, effectIndex)
                    : EffectPictureProcessing.Compute(effect, context, values);
                if (value is IPicture p) pictures.Add(p);
                ValueProviderFrameContext.NodeObserver?.Invoke(effect, value);
            }
            var outputId = node.MainOutputId.Length > 0 ? node.MainOutputId : Types.GetOutputField(node.Provider).Id;
            var result = new Dictionary<string, object?> { [outputId] = value };
            DynamicEffectBindings.ValidateOutputValues(node.Provider, result, Types, frame);
            return result;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) EffectProviderFailure.Attach(ex, node.Provider.Id);
            Logger.Log(ex, $"Compute inline provider {node.Provider.Id}, frame {frame}", this);
            throw;
        }
        finally
        {
            foreach (var picture in pictures) picture.Dispose();
        }
    }

    private sealed class ValueField(InlineValueGraph graph, string source, string fieldId,
        EffectArgumentFieldDescriptor output, object? fallback) : IValueProviderEffect
    {
        public bool IsDeterministic => graph.IsDeterministic;

        public string Id { get; set; } = fieldId;
        public string TypeName => "__InlineOutputField__";
        public string FromPlugin => output.FromPlugin;
        public string Name { get; set; } = fieldId;
        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }
        public bool IsReorderable => false;
        public string? BindedEffectProvidingSystemID { get; set; } = source;
        public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
        public Dictionary<string, object> Parameters { get; } = new();
        public bool IsDynamic => true;
        public bool IsDynamicAtRenderTime => true;
        public EffectArgumentFieldType FieldType => output.FieldType;
        public EffectPortTypeContract? TypeContract => output.TypeContract;
        public object? DataFormat => output.DataFormat;
        public string DefaultValue { get; set; } = output.DefaultValue;
        public string MinValue { get; set; } = output.MinValue;
        public string MaxValue { get; set; } = output.MaxValue;
        public string[]? PresetOptions { get; set; } = output.PresetOptions;
        public string? Remarks { get; set; } = output.Remarks;
        public void Initialize() { }
        public Func<object> GetGetter() => () => graph.GetValue(source) is { } value
            && !ReferenceEquals(value, EffectBranchState.Inactive)
                ? value is IAudioSamples<float> audio ? EffectFieldTypes.CopyAudio(audio) : value : fallback!;
        public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException();
    }
}
