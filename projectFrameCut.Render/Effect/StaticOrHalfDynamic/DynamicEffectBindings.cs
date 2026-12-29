using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

public static class DynamicEffectBindings
{
    public static bool IsGraphEffect(IEffect effect) => effect is IRenderEffectPipeline or NativeDynamicEffectGraph
        or DynamicMixtureGraph or FullDynamicVectorPipeline or FullDynamicMixturePipeline or SpeedVarianceStage;

    public static bool IsGraphProvider(IEffectProvider p) => p is RenderOutputProvider or AudioOutputProvider
        || p.Stage == EffectStage.Parameters && p.Target.HasFlag(EffectTarget.ValueProvider)
        || p.Stage == EffectStage.SpeedVariance && (p.TypeOfEffect == EffectType.SpeedVarianceProvider || p.Target.HasFlag(EffectTarget.ValueProvider))
        || p.Stage == EffectStage.Composition && (p.TypeOfEffect is EffectType.MixtureProvider or EffectType.AudioMixtureProvider or EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect
            || p.IsRenderingPictureEffect() || p.Target.HasFlag(EffectTarget.ValueProvider))
        || p.Stage is EffectStage.Render or EffectStage.VectorContent && p is not ClipArgumentProvider && p.TypeOfEffect is
        EffectType.NormalEffect or EffectType.ContinuousEffect or EffectType.ClipPositionProvider
        or EffectType.ContinuousClipPositionProvider or EffectType.NonIPictureOutputValueProvider or EffectType.FullDynamicValueProviderEffect
        or EffectType.VectorPictureEffect or EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect;

    public static bool CanBindOutput(IEffectProvider p) => p is not (ClipArgumentProvider or RenderOutputProvider or AudioOutputProvider or EffectVariableWriteProvider or IClipValueEndpointProvider { IsExport: true })
        && (p.Target.HasFlag(EffectTarget.ValueProvider)
            || p.Stage is EffectStage.Render or EffectStage.VectorContent or EffectStage.Text or EffectStage.Composition or EffectStage.SpeedVariance);

    public static Dictionary<string, IEffectArgumentField> InputFields(IEffectProvider p)
    {
        var fields = p.InFields.ToDictionary(x => x.Key, x => (IEffectArgumentField)x.Value);
        foreach (var field in p.Fields) fields[field.Key] = field.Value;
        fields.Remove(EffectProviderAnchorExtensions.OutputKey);
        fields.Remove(EffectProviderAnchorExtensions.OutputFieldKey);
        return fields;
    }

    public static bool RequiresGraph(IReadOnlyDictionary<Guid, IEffectProvider>? providers)
    {
        if (providers is null) return false;
        if (providers.Values.Any(p => p is RenderOutputProvider || p.Stage is EffectStage.Render or EffectStage.Composition or EffectStage.SpeedVariance or EffectStage.Parameters)) return true;
        if (providers.Values.Any(p => p is IClipValueEndpointProvider || p.HasNamedOutputs() || p.GetFinalOutputFieldId() is not null
            || InputFields(p).Values.Any(f => f.FieldType.HasFlag(EffectArgumentFieldType.Any)
                || f.TypeContract is not null
                || f.FieldType.BaseType() == EffectArgumentFieldType.AudioSample)
            || p.GetOutputFields().Values.Any(f => f.FieldType.HasFlag(EffectArgumentFieldType.Any)
                || f.TypeContract is not null
                || f.FieldType.BaseType() == EffectArgumentFieldType.AudioSample)
            || p.AnchorsBindingState.Values.Contains(ValueProviderFrameContext.BuiltInAudioSampleProviderId)
            || p.AnchorsBindingState.Any(x => !EffectProviderAnchorExtensions.IsOutputBindingKey(x.Key)
                && x.Value.StartsWith("provider://", StringComparison.Ordinal)))) return true;
        var consumers = new Dictionary<string, int>();
        foreach (var p in providers.Values.Where(IsGraphProvider))
        {
            if (p.HasNamedOutputs()) return true;
            var fields = InputFields(p);
            if ((p.TypeOfEffect is EffectType.NormalEffect or EffectType.ContinuousEffect)
                && (!p.HasMainPictureInput() || !(p.GetSingleOutputField()?.FieldType.IsContent() ?? false))) return true;
            if (fields.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var main)
                && (!main.FieldType.IsContent() || p.TypeOfEffect == EffectType.NonIPictureOutputValueProvider)) return true;
            if (fields.Any(x => x.Key != EffectProviderAnchorExtensions.InputKey && x.Value.FieldType.IsContent())) return true;
            foreach (var binding in p.EnumerateFieldBindings())
                if (binding.Value == IEffectProvider.InputAnchorGUID.ToString()
                    || EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out var outputId)
                        && providers.TryGetValue(id, out var source) && source.TryGetOutputField(outputId, out var output)
                        && output.FieldType.IsContent()) return true;
            if (p.HasMainPictureInput())
            {
                var source = p.GetMainInputSource();
                if (source == IEffectProvider.NoConnectionGUID.ToString()) continue;
                consumers[source] = consumers.GetValueOrDefault(source) + 1;
            }
        }
        return consumers.Values.Any(n => n > 1);
    }

    public static bool CanInlineValue(IEffectProvider provider, IReadOnlyDictionary<Guid, IEffectProvider> providers, HashSet<Guid>? seen = null,
        EffectFieldTypeResolution? types = null)
    {
        if (provider.Stage == EffectStage.SpeedVariance || provider is EffectVariableProvider or ConditionalLoopNodeEffectProvider) return false;
        if (provider is IClipValueEndpointProvider { IsExport: false }) return true;
        types ??= new(providers);
        return CanInlineValue(provider, providers, types, seen is null ? [] : new(seen), new());
    }

    private static bool CanInlineValue(IEffectProvider provider, IReadOnlyDictionary<Guid, IEffectProvider> providers,
        EffectFieldTypeResolution types, HashSet<Guid> visiting, Dictionary<Guid, bool> cache)
    {
        if (visiting.Contains(provider.Id)) return false;
        if (cache.TryGetValue(provider.Id, out var result)) return result;
        visiting.Add(provider.Id);
        try
        {
            if (provider is IClipValueEndpointProvider { IsExport: false }) return cache[provider.Id] = true;
            if (provider.Stage == EffectStage.SpeedVariance
                || provider is EffectVariableProvider or ConditionalLoopNodeEffectProvider or IClipValueEndpointProvider { IsExport: true }
                || !provider.Target.HasFlag(EffectTarget.ValueProvider)
                || provider.GetOutputFields().Keys.Any(key => types.GetOutputType(provider, key).IsContent()
                    || types.GetOutputType(provider, key).HasFlag(EffectArgumentFieldType.Any))
                || InputFields(provider).Any(p => types.GetInputType(provider, p.Key).IsContent()
                    || p.Value is StaticEffectArgumentField { Value: projectFrameCut.Drawing.Base.IPicture or projectFrameCut.Drawing.Vector.VectorPicture }
                        or DynamicEffectParamField { StaticFallbackValue: projectFrameCut.Drawing.Base.IPicture or projectFrameCut.Drawing.Vector.VectorPicture }))
                return cache[provider.Id] = false;
            foreach (var binding in provider.EnumerateFieldBindings())
            {
                if (binding.Value == IEffectProvider.NoConnectionGUID.ToString()
                    || ValueProviderFrameContext.IsBuiltInSource(binding.Value)) continue;
                if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out var outputId)
                    || !providers.TryGetValue(id, out var source) || !source.TryGetOutputField(outputId, out _)
                    || !CanInlineValue(source, providers, types, visiting, cache)) return cache[provider.Id] = false;
            }
            return cache[provider.Id] = true;
        }
        finally { visiting.Remove(provider.Id); }
    }

    public static IReadOnlyList<EffectBindingHelper.BindingDiagnostic> Normalize(IDictionary<Guid, IEffectProvider> providers)
    {
        if (providers.Values.Any(p => p.TypeOfEffect == EffectType.MixtureProvider))
            Compose.MixtureBindings.EnsureSources(providers);
        if (providers.Values.Any(p => p.TypeOfEffect == EffectType.AudioMixtureProvider))
            Compose.AudioMixtureBindings.EnsureSources(providers);
        var diagnostics = new List<EffectBindingHelper.BindingDiagnostic>();
        foreach (var p in providers.Values)
        {
            var fields = InputFields(p);
            var state = new Dictionary<string, string>(p.AnchorsBindingState);
            if (p.TypeOfEffect == EffectType.SpeedVarianceProvider && p.Stage != EffectStage.SpeedVariance)
            {
                if (state.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var source) && source != IEffectProvider.NoConnectionGUID.ToString()
                    || p.IsFinalOutputSource())
                    Logger.LogDiagnostic($"Cleared picture anchors on {p.TypeName} provider {p.Id}.");
                state[EffectProviderAnchorExtensions.InputKey] = IEffectProvider.NoConnectionGUID.ToString();
                state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                state.Remove(EffectProviderAnchorExtensions.OutputFieldKey);
            }
            else if (p.Stage == EffectStage.SpeedVariance)
            {
                if (!fields.ContainsKey(EffectProviderAnchorExtensions.InputKey)) state.Remove(EffectProviderAnchorExtensions.InputKey);
                if (p is ClassicSpeedVarianceProviderEffectProvider or ReverseSpeedVarianceProviderEffectProvider or CustomToSpeedVarianceProvider)
                    state.Remove("Upstream");
            }
            foreach (var key in state.Keys.ToArray())
            {
                if (key == EffectProviderAnchorExtensions.OutputFieldKey) continue;
                if (!EffectProviderAnchorExtensions.IsOutputBindingKey(key)
                    && state[key]?.StartsWith("builtin://speed-", StringComparison.Ordinal) == true)
                {
                    state.Remove(key);
                    continue;
                }
                if (EffectProviderOutputExtensions.TryParseOutputSourceId(state[key], out var id, out var outputId))
                    state[key] = outputId is null ? id.ToString() : EffectProviderOutputExtensions.CreateOutputSourceId(id, outputId);
                else state[key] = state[key] switch
                {
                    "__Builtin_frame" => ValueProviderFrameContext.BuiltInFrameProviderId,
                    "__Builtin_progress" => ValueProviderFrameContext.BuiltInProgressProviderId,
                    _ => state[key],
                };
                if (key != EffectProviderAnchorExtensions.InputKey && !EffectProviderAnchorExtensions.IsOutputBindingKey(key) && !fields.ContainsKey(key) && p is not ClipArgumentProvider)
                {
                    state.Remove(key);
                    diagnostics.Add(new(p.Id, "UnknownBindingKey", $"Removed unknown binding '{key}' from {p.Id}."));
                }
            }
            p.AnchorsBindingState = state;
        }
        return diagnostics;
    }

    internal static bool IsInitializationBinding(string binding, IReadOnlyDictionary<Guid, IEffectProvider> providers,
        Func<Guid, bool>? effectsAreDeterministic = null)
    {
        var visiting = new HashSet<Guid>();
        var results = new Dictionary<Guid, bool>();
        bool Visit(string source)
        {
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _)
                || !providers.TryGetValue(id, out var node) || node.Stage != EffectStage.Parameters || !node.Enabled
                || !node.IsDeterministic || !node.IsFrameIndependent || !visiting.Add(id)) return false;
            try
            {
                if (results.TryGetValue(id, out var result)) return result;
                return results[id] = (effectsAreDeterministic?.Invoke(id) ?? true)
                    && node.AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key)
                        && p.Value != IEffectProvider.NoConnectionGUID.ToString()).All(p => Visit(p.Value));
            }
            finally { visiting.Remove(id); }
        }
        return Visit(binding);
    }

    public static IReadOnlyList<EffectBindingHelper.BindingDiagnostic> Validate(IReadOnlyDictionary<Guid, IEffectProvider> providers, EffectFieldTypeResolution? types = null, bool forward = false)
    {
        types ??= new(providers);
        var errors = types.Diagnostics.Where(d => providers.TryGetValue(d.ProviderId, out var provider)
            && !(forward && d.Code == "BindingCycle" && IsGraphProvider(provider) && DynamicEffectCalculation.Supports(provider.Stage)))
            .Select(d => new EffectBindingHelper.BindingDiagnostic(d.ProviderId, d.Code, d.Message) { FieldId = d.FieldId }).ToList();
        var inlineable = new Dictionary<Guid, bool>();
        var inlineVisiting = new HashSet<Guid>();
        foreach (var group in providers.Values.Where(p => p.IsFinalOutputSource()).GroupBy(p => p.Stage))
        {
            if (group.Count() > 1)
                errors.AddRange(group.Select(p => new EffectBindingHelper.BindingDiagnostic(p.Id, "MultipleFinalOutputs", $"Multiple providers feed {group.Key} output.")));
            foreach (var p in group)
                if (!p.TryGetOutputField(p.GetFinalOutputFieldId(), out var output)
                    || !(EffectFieldTypes.AreCompatible(types.GetOutputType(p, output.Id), p.Stage.GetContentType())
                        || p.Stage == EffectStage.Composition && types.GetOutputType(p, output.Id).BaseType() == EffectArgumentFieldType.AudioSample)
                    || !CanBindOutput(p))
                    errors.Add(new(p.Id, "InvalidFinalOutput", $"Provider {p.Id} cannot produce the {p.Stage} output."));
        }
        if (providers.Values.OfType<ClipArgumentProvider>().Count() > 1)
            errors.AddRange(providers.Values.OfType<ClipArgumentProvider>().Select(p => new EffectBindingHelper.BindingDiagnostic(p.Id, "MultipleClipArguments", "A clip can only have one argument provider.")));

        bool TimingDependsOnOutput(IEffectProvider source, HashSet<Guid> seen)
        {
            if (!seen.Add(source.Id)) return false;
            return source.AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key))
                .Any(p => p.Value == ValueProviderFrameContext.BuiltInAudioSampleProviderId
                    || EffectProviderOutputExtensions.TryParseOutputSourceId(p.Value, out var id, out _) && providers.TryGetValue(id, out var upstream)
                        && TimingDependsOnOutput(upstream, seen));
        }
        bool DependsOnGlobalMix(string? source, HashSet<Guid> seen)
        {
            if (source == ValueProviderFrameContext.BuiltInAudioSampleProviderId) return true;
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _)
                || !seen.Add(id) || !providers.TryGetValue(id, out var upstream) || !upstream.Enabled) return false;
            return upstream.AnchorsBindingState.Where(b => !EffectProviderAnchorExtensions.IsOutputBindingKey(b.Key))
                .Any(b => DependsOnGlobalMix(b.Value, seen));
        }
        foreach (var output in providers.Values.OfType<RenderOutputProvider>().Where(p => p.Enabled))
            foreach (var field in new[] { RenderOutputProvider.AudioKey, RenderOutputProvider.ShouldRenderKey, RenderOutputProvider.TtsTextKey })
                if (DependsOnGlobalMix(output.AnchorsBindingState.GetValueOrDefault(field), []))
                    errors.Add(new(output.Id, "AudioDependencyCycle", "Global mixed audio cannot depend on itself through clip audio or visibility.") { FieldId = field });
        foreach (var p in providers.Values)
        {
            try { EffectStages.Validate(p); }
            catch (Exception ex) { errors.Add(new(p.Id, "UnsupportedStage", ex.Message)); }
            if (p.Stage == EffectStage.Parameters && (p.IsFinalOutputSource() || p is not ClipArgumentProvider && !IsGraphProvider(p)))
                errors.Add(new(p.Id, "InvalidParameterGraph", $"Provider {p.Id} cannot run in the parameter stage."));
            if (p.Stage == EffectStage.SpeedVariance && (!IsGraphProvider(p) || p is IClipValueEndpointProvider))
                errors.Add(new(p.Id, "InvalidSpeedGraph", $"Provider {p.Id} cannot run before clip timing is resolved."));
            if (p is ConditionalLoopNodeEffectProvider { Enabled: true } && !forward)
                errors.Add(new(p.Id, "LoopRequiresDynamicCalculation", "Conditional loops require dynamic calculation."));
            if (p is EffectVariableProvider variable)
            {
                if (p.Enabled && (!forward || !DynamicEffectCalculation.Supports(p.Stage)))
                    errors.Add(new(p.Id, "VariableRequiresDynamicCalculation", "Variables require dynamic calculation in a supported stage."));
                if (!EffectVariableProvider.SupportsType(variable.ValueType))
                    errors.Add(new(p.Id, "InvalidVariableType", $"Variable {p.Id} has an unsupported value type."));
                if (variable.VariableId == Guid.Empty || providers.Values.OfType<EffectVariableProvider>()
                    .Any(v => v.VariableId == variable.VariableId && (v.Stage != variable.Stage || v.ValueType != variable.ValueType)))
                    errors.Add(new(p.Id, "InvalidVariableReference", $"Variable endpoint {p.Id} has an incompatible variable."));
            }
            if (p is IClipValueEndpointProvider { IsExport: false } input
                && providers.GetValueOrDefault(input.SourceEndpointId) is IClipValueEndpointProvider { IsExport: true } endpointOutput
                && !endpointOutput.CanPassTo(p.Stage, true, providers.Values))
                errors.Add(new(p.Id, "InvalidStageEndpoint", $"Endpoint {p.Id} does not follow source stage {endpointOutput.Stage}."));
            var fields = InputFields(p);
            if (p.TypeOfEffect == EffectType.MixtureProvider
                && (!fields.TryGetValue(MixtureProviderBase.UpperInputKey, out var upper) || !upper.FieldType.HasFlag(EffectArgumentFieldType.IPicture)
                    || !fields.TryGetValue(MixtureProviderBase.LowerInputKey, out var lower) || !lower.FieldType.HasFlag(EffectArgumentFieldType.IPicture)
                    || !(p.GetSingleOutputField()?.FieldType.HasFlag(EffectArgumentFieldType.IPicture) ?? false)))
                errors.Add(new(p.Id, "InvalidMixturePorts", $"Mixture {p.Id} must declare upper and lower picture inputs and a picture output."));
            if (p.TypeOfEffect == EffectType.AudioMixtureProvider
                && (!fields.TryGetValue(AudioMixtureProviderBase.UpperInputKey, out var upperAudio) || !upperAudio.FieldType.HasFlag(EffectArgumentFieldType.AudioSample)
                    || !fields.TryGetValue(AudioMixtureProviderBase.LowerInputKey, out var lowerAudio) || !lowerAudio.FieldType.HasFlag(EffectArgumentFieldType.AudioSample)
                    || !(p.GetSingleOutputField()?.FieldType.HasFlag(EffectArgumentFieldType.AudioSample) ?? false)))
                errors.Add(new(p.Id, "InvalidAudioMixturePorts", $"Audio mixture {p.Id} must declare upper and lower audio inputs and an audio output."));
            if (p.HasNamedOutputs())
            {
                if (!IsGraphProvider(p) && !CanInlineValue(p, providers, types: types))
                    errors.Add(new(p.Id, "UnsupportedMultipleOutputStage", $"Provider {p.Id} cannot produce values in stage {p.Stage}."));
                if (p.OutFields.Count == 0 || p.OutFields.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Key != x.Value.Id))
                    errors.Add(new(p.Id, "InvalidOutputPorts", $"Provider {p.Id} must declare nonempty output IDs matching their descriptors."));
            }
            bool WrongContent(EffectArgumentFieldType type) =>
                p.Stage == EffectStage.Parameters && type.BaseType() is EffectArgumentFieldType.FrameAsParameterFlow or EffectArgumentFieldType.AudioSample
                || type.IsContent()
                && !EffectFieldTypes.AreCompatible(type, p.Stage.GetContentType())
                || p.Stage == EffectStage.SpeedVariance && type.BaseType() == EffectArgumentFieldType.AudioSample;
            if (IsGraphProvider(p) && (p.GetOutputFields().Keys.Any(key => WrongContent(types.GetOutputType(p, key)))
                || fields.Keys.Any(key => WrongContent(types.GetInputType(p, key)))))
                errors.Add(new(p.Id, "UnsupportedGraphInput", $"Provider {p.Id} declares content from another stage."));
            foreach (var binding in p.AnchorsBindingState.Where(x => !EffectProviderAnchorExtensions.IsOutputBindingKey(x.Key)))
            {
                if (binding.Value == IEffectProvider.NoConnectionGUID.ToString()) continue;
                if (!fields.TryGetValue(binding.Key, out var field))
                {
                    errors.Add(new(p.Id, "UnknownFieldBinding", $"Provider {p.Id} has no input '{binding.Key}'.") { FieldId = binding.Key });
                    continue;
                }
                if (field.FieldType.HasFlag(EffectArgumentFieldType.CannotBeDynamic))
                    errors.Add(new(p.Id, "FieldCannotBeDynamic", $"Input '{binding.Key}' on {p.Id} cannot be bound.") { FieldId = binding.Key });
                if (p.InFields.GetValueOrDefault(binding.Key) is ClipArgumentFieldDescriptor { Evaluation: ClipArgumentEvaluation.Initialization }
                    && !IsInitializationBinding(binding.Value, providers))
                    errors.Add(new(p.Id, "FrameDependentInitializationArgument", $"Input '{binding.Key}' on {p.Id} requires an initialization-time value.")
                    { FieldId = binding.Key });
                var inputType = types.GetInputType(p, binding.Key);
                if (ValueProviderFrameContext.IsBuiltInSource(binding.Value))
                {
                    var sourceType = ValueProviderFrameContext.SourceType(binding.Value);
                    if (p.Stage == EffectStage.SpeedVariance)
                        errors.Add(new(p.Id, "InvalidSpeedSource", $"Source '{binding.Value}' is unavailable in {p.Stage}.") { FieldId = binding.Key });
                    if (binding.Value is ValueProviderFrameContext.ClipAudioProviderId or ValueProviderFrameContext.ClipPositionProviderId
                        && p.Stage != EffectStage.Render
                        && !(p.Stage == EffectStage.Parameters && binding.Value == ValueProviderFrameContext.ClipPositionProviderId))
                        errors.Add(new(p.Id, "InvalidRenderSource", "Clip audio and position sources belong to the render stage.") { FieldId = binding.Key });
                    if (sourceType == EffectArgumentFieldType.AudioSample && !ValueProviderFrameContext.SupportsAudioSample(p.Stage))
                        errors.Add(new(p.Id, "UnsupportedAudioSampleStage", $"Final mixed audio cannot feed stage {p.Stage} on {p.Id}.") { FieldId = binding.Key });
                    if (!EffectFieldTypes.AreCompatible(sourceType, inputType, null, types.GetInputContract(p, binding.Key)))
                        errors.Add(new(p.Id, "IncompatibleInput", $"Built-in source cannot feed '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                    continue;
                }
                if (binding.Value == IEffectProvider.InputAnchorGUID.ToString())
                {
                    if (p.Stage == EffectStage.Parameters || !EffectFieldTypes.AreCompatible(p.Stage.GetContentType(), inputType, null, types.GetInputContract(p, binding.Key))
                        || !IsGraphProvider(p) && binding.Key != EffectProviderAnchorExtensions.InputKey
                            && inputType.BaseType() != p.Stage.GetContentType().BaseType())
                        errors.Add(new(p.Id, "IncompatibleInput", $"The {p.Stage} input cannot feed '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                    continue;
                }
                if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out var outputId) || !providers.TryGetValue(id, out var source))
                {
                    errors.Add(new(p.Id, "DanglingFieldBinding", $"Missing source '{binding.Value}' for '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                    continue;
                }
                if (!source.TryGetOutputField(outputId, out var output))
                {
                    errors.Add(new(p.Id, "UnknownOutputPort", $"Source {id} requires a valid output port for '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                    continue;
                }
                if (source is IClipValueEndpointProvider { IsExport: true })
                    errors.Add(new(p.Id, "EndpointIsNotLocalSource", "Export endpoints can only be read through another clip's endpoint input.") { FieldId = binding.Key });
                else if (!CanBindOutput(source))
                    errors.Add(new(p.Id, "UnsupportedBindingSource", $"Provider {id} cannot feed '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                if (p.TypeOfEffect == EffectType.Transform
                    && (!CanInlineValue(source, providers, types: types) || TimingDependsOnOutput(source, [])))
                    errors.Add(new(p.Id, "CompositionTimingDependency", "Timing and transition parameters cannot depend on the composition picture graph.") { FieldId = binding.Key });
                var outputType = types.GetOutputType(source, output.Id);
                if (!outputType.HasFlag(EffectArgumentFieldType.Any) && !EffectFieldTypes.AreCompatible(outputType, inputType,
                    types.GetOutputContract(source, output.Id), types.GetInputContract(p, binding.Key)))
                    errors.Add(new(p.Id, "IncompatibleInput", $"Provider {id} cannot feed '{binding.Key}' on {p.Id}.") { FieldId = binding.Key });
                if (p.Stage != source.Stage && !EffectStages.CanReadParameterValue(source, p.Stage, outputType))
                    errors.Add(new(p.Id, "CrossStageBinding", $"Binding '{binding.Key}' on {p.Id} crosses picture-processing stages.") { FieldId = binding.Key });
                if (p.Stage is EffectStage.Text or EffectStage.VectorContent && p.Stage == source.Stage
                    && binding.Key == EffectProviderAnchorExtensions.InputKey && !source.CanConnectContent(p, outputId, types))
                    errors.Add(new(p.Id, "IncompatibleContentInput", $"Provider {id} cannot feed native content on {p.Id}.") { FieldId = binding.Key });
            }
        }
        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        void Visit(Guid id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id))
            {
                errors.Add(new(id, "BindingCycle", $"Effect input cycle at provider {id}."));
                return;
            }
            foreach (var source in providers[id].AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key))
                .Select(p => EffectProviderOutputExtensions.TryParseOutputSourceId(p.Value, out var next, out _) ? next : IEffectProvider.NoConnectionGUID).Distinct())
                if (providers.ContainsKey(source) && !(forward && DynamicEffectCalculation.Supports(providers[id].Stage)
                    && providers[source].Stage == providers[id].Stage && IsGraphProvider(providers[id]) && IsGraphProvider(providers[source]))) Visit(source);
            visiting.Remove(id);
            visited.Add(id);
        }
        foreach (var id in providers.Keys) Visit(id);
        return errors.Distinct().ToArray();
    }

    public static void ValidateOutputValues(IEffectProvider provider, IReadOnlyDictionary<string, object?> outputs,
        EffectFieldTypeResolution? types = null, uint? frame = null)
    {
        types ??= new(new Dictionary<Guid, IEffectProvider> { [provider.Id] = provider });
        var fields = types.GetContext(provider.Id).State.Outputs;
        foreach (var key in outputs.Keys)
            if (!fields.ContainsKey(key)) throw new InvalidOperationException($"Provider {provider.Id} returned unknown output '{key}'.");
        foreach (var (key, field) in fields)
        {
            if (!outputs.TryGetValue(key, out var value))
                throw new InvalidOperationException($"Provider {provider.Id} returned a missing output '{key}', frame {frame}.");
            if (ReferenceEquals(value, EffectBranchState.Inactive)) continue;
            if (provider.HasNamedOutputs() && types.GetOutputType(provider, key).HasFlag(EffectArgumentFieldType.Any))
            {
                if (value is null && field.FieldType.HasFlag(EffectArgumentFieldType.Mandatory))
                    throw new InvalidOperationException($"Provider {provider.Id} returned no value for mandatory output '{key}', frame {frame}.");
                continue;
            }
            types.ValidateValue(provider, key, false, field, value, frame);
        }
    }

    public static void ValidateMultipleOutputEffects(IEffectProvider provider, IEffect[] effects)
    {
        if (provider.HasNamedOutputs() && (effects.Length == 0 || effects[^1] is not (IMultipleOutputEffect or IFullDynamicValueProviderEffect)
            || effects.Take(effects.Length - 1).Any(e => e is IMultipleOutputEffect or IFullDynamicValueProviderEffect)))
            throw new InvalidOperationException($"Provider {provider.Id} must end with exactly one multiple-output effect.");
        if (!provider.HasNamedOutputs() && effects.Any(e => e is IMultipleOutputEffect))
            throw new InvalidOperationException($"Provider {provider.Id} must declare its multiple output ports.");
    }
}
