using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

/// <summary>
/// Computes one node of an effect graph from already resolved inputs.
/// </summary>
/// <remarks>
/// The evaluator never schedules or traverses the graph by itself: every input lookup goes through
/// <see cref="IDynamicEffectInputResolver"/>. The legacy pull based evaluation passes a resolver that
/// recursively evaluates upstream nodes, while the dynamic calculation engine passes the inputs that
/// were delivered to the node by the branch scheduler. Keeping the compute path shared means both
/// modes apply exactly the same conversion, validation and picture lifetime rules.
/// </remarks>
internal sealed class DynamicEffectNodeEvaluator(DynamicEffectFrame frame, Guid id, IDynamicEffectInputResolver resolver)
{
    private readonly DynamicEffectNode node = frame.Nodes[id];
    private DynamicEffectValue? mainInput;
    private bool hasMainInput;
    private string? conditionKey;
    private bool conditionValue;
    private bool hasCondition;

    private EffectArgumentFieldDescriptor OutputField(IEffectProvider provider)
        => node.MainOutputField ?? frame.Types.GetOutputField(provider);

    private string OutputSourceId(string outputId)
        => node.OutputSourceIds.TryGetValue(outputId, out var sourceId)
            ? sourceId : EffectProviderOutputExtensions.CreateOutputSourceId(node.Provider.Id, outputId);

    public DynamicEffectValue Evaluate()
    {
        var provider = node.Provider;
        var initialPosition = frame.InitialPosition;
        var preserveAspect = frame.PreserveAspect;
        var width = frame.Width;
        var height = frame.Height;
        var relativeWidth = frame.RelativeWidth;
        var relativeHeight = frame.RelativeHeight;
        var cancellationToken = frame.CancellationToken;
        try
        {
            if (frame.Stage == EffectStage.SpeedVariance && node.Enabled && node.Effects is [ISpeedVarianceProvider speed])
            {
                var field = OutputField(provider);
                frame.Types.ValidateValue(provider, field.Id, false, field, speed, frame.Frame);
                if (speed is not CustomToSpeedVarianceEffect) frame.AfterNode?.Invoke(speed, speed);
                return new(speed, initialPosition, preserveAspect);
            }
            if (provider is MixtureSourceProvider mixtureSource)
            {
                if (!node.Enabled) throw new InvalidOperationException($"Mixture source {id} is disabled.");
                return mixtureSource.IsUnder
                    ? new(frame.UnderPicture ?? throw new InvalidOperationException("The underlying picture is unavailable."),
                        new(0, 0, width, height, false), false)
                    : new(frame.Source, initialPosition, preserveAspect);
            }
            if (provider is AudioMixtureSourceProvider audioSource)
            {
                if (!node.Enabled) throw new InvalidOperationException($"Audio mixture source {id} is disabled.");
                return audioSource.IsUnder
                    ? new(frame.UnderAudio ?? throw new InvalidOperationException("The underlying audio is unavailable."), initialPosition, preserveAspect)
                    : new(frame.Source, initialPosition, preserveAspect);
            }
            if (provider is IClipValueEndpointProvider { IsExport: false } endpointInput)
            {
                if (!node.Enabled || frame.Clip is null || ClipValueFrameContext.Current is null)
                    throw new ClipValueBindingException($"Endpoint input {id} on clip {frame.Clip?.Id}, frame {frame.Frame}, is unavailable.");
                object? imported = frame.Copy(ClipValueFrameContext.Current.Read(frame.Clip, frame.Frame, endpointInput));
                var field = OutputField(provider);
                frame.Types.ValidateValue(provider, field.Id, false, field, imported, frame.Frame);
                ValueProviderFrameContext.Set(node.IdString, imported);
                ValueProviderFrameContext.Set(OutputSourceId(field.Id), imported);
                foreach (var effect in node.Effects) frame.AfterNode?.Invoke(effect, imported);
                return new(imported, initialPosition, preserveAspect);
            }
            bool multiple = provider.HasNamedOutputs();
            if (multiple && (!node.Enabled || node.Effects.Length == 0 || !frame.EffectProgress(node.Effects[^1]).HasValue))
                return new(null, initialPosition, preserveAspect, new Dictionary<string, object?>());
            bool useDefault = provider is IsUpstreamAvailableOrDefaultEffectProvider;
            List<(IEffect Effect, float Progress, int Index)>? activeEffects = null;
            if (node.Enabled)
            {
                var nodeEffects = node.Effects;
                for (int i = 0; i < nodeEffects.Length; i++)
                    if (frame.EffectProgress(nodeEffects[i]) is { } effectProgress)
                        (activeEffects ??= new(nodeEffects.Length)).Add((nodeEffects[i], effectProgress, i));
            }
            int activeCount = activeEffects?.Count ?? 0;
            var input = MainInput(useDefault && activeCount > 0);
            if (provider.TypeOfEffect is EffectType.MixtureProvider or EffectType.AudioMixtureProvider && activeCount == 0)
                return resolver.Resolve(node.Bindings.GetValueOrDefault(MixtureProviderBase.UpperInputKey));
            if (useDefault && activeCount > 0 && (input.Value is null || input.IsInactive))
                input = resolver.Resolve(node.Bindings.GetValueOrDefault("DefaultValue"));
            if (input.IsInactive) return frame.CreateInactive(node);
            if (provider is IClipValueEndpointProvider { IsExport: true } && input.Value is null)
                throw new ClipValueBindingException($"Endpoint {id} on clip {frame.Clip?.Id}, frame {frame.Frame}, has no source value.");
            var position = input.Value is ClipPositionTuple inputPosition ? initialPosition.Apply(inputPosition)
                : input.Value is IPicture ? input.Position : initialPosition;
            bool aspect = input.Value is IPicture ? input.PreserveAspect : preserveAspect;
            node.Fields.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var main);
            object? value = input.Value ?? (main is null || useDefault ? null : frame.Fallback(main));
            IReadOnlyDictionary<string, object?>? outputs = null;
            if (activeCount == 0)
            {
                if (main is null || (main.FieldType.HasFlag(EffectArgumentFieldType.Any)
                    ? !EffectFieldTypes.Accepts(frame.Types.GetOutputType(provider), value, frame.Types.GetOutputContract(provider))
                    : !EffectFieldTypes.AreCompatible(frame.Types.GetInputType(provider, EffectProviderAnchorExtensions.InputKey),
                        frame.Types.GetOutputType(provider), frame.Types.GetInputContract(provider, EffectProviderAnchorExtensions.InputKey),
                        frame.Types.GetOutputContract(provider)))) value = null;
                if (value is IHwAccelPicture) value = frame.Copy(value);
            }
            else
            {
                if (main is not null)
                {
                    value = EffectFieldTypes.ConvertInput(main.FieldType, value, false);
                    if (value is IHwAccelPicture hardwareInput) frame.Track(hardwareInput);
                }
                if (main is not null && value is null && main.FieldType.IsContent())
                    throw new InvalidOperationException($"Invalid primary input on provider {id}.");
                if (main is not null)
                    frame.Types.ValidateValue(provider, EffectProviderAnchorExtensions.InputKey, true, main, value, frame.Frame);
                string? selectedKey = provider is IfConditionNodeEffectProvider
                    ? (ReadCondition(IfConditionNodeEffectProvider.ConditionKey) ? "TrueValue" : "FalseValue") : null;
                var selectedInput = selectedKey is null ? null : resolver.Resolve(node.Bindings.GetValueOrDefault(selectedKey));
                if (selectedKey is not null && string.IsNullOrEmpty(node.Bindings.GetValueOrDefault(selectedKey))
                    && node.Fields.TryGetValue(selectedKey, out var selectedField) && StaticValue(selectedField) is { } staticSelected)
                    selectedInput = new(staticSelected, initialPosition, preserveAspect);
                if (selectedInput?.IsInactive is true) return frame.CreateInactive(node);
                if (provider is IfConditionNodeEffectProvider && selectedInput is { Value: null })
                {
                    // 选中的分支没有接入任何值：整条条件支路视为未激活，而不是把 null 传给下游的强制画面输入。
                    if (frame.Stage != EffectStage.SpeedVariance && Logger.DiagnosticLogEnabled)
                        Logger.LogDiagnostic($"If-condition provider {id} selected an empty branch, clip {frame.Clip?.Id}, frame {frame.Frame}.");
                    return frame.CreateInactive(node);
                }
                if (selectedInput?.Value is IPicture)
                {
                    position = selectedInput.Position;
                    aspect = selectedInput.PreserveAspect;
                }
                var parameters = new Dictionary<string, object?>();
                var values = new Dictionary<string, object?>();
                foreach (var (key, field) in node.Fields)
                {
                    if (key == EffectProviderAnchorExtensions.InputKey) continue;
                    if (useDefault && key == "DefaultValue") continue;
                    if (selectedKey is not null && (key is "TrueValue" or "FalseValue") && key != selectedKey) continue;
                    var binding = node.Bindings.GetValueOrDefault(key);
                    object? parameter;
                    if (provider is ConditionComputeNodeEffectProvider && key == ConditionComputeNodeEffectProvider.ConditionKey
                        || provider is IfConditionNodeEffectProvider && key == IfConditionNodeEffectProvider.ConditionKey)
                        parameter = ReadCondition(key);
                    else
                    {
                        var resolved = key == selectedKey ? selectedInput!.Value : resolver.Resolve(binding).Value;
                        if (ReferenceEquals(resolved, EffectBranchState.Inactive)) return frame.CreateInactive(node);
                        if (provider is EqualityComparisonNodeEffectProvider && (key is "A" or "B")
                            && string.IsNullOrEmpty(binding) && StaticValue(field) is { } staticOperand) resolved = staticOperand;
                        var fallback = provider.TypeOfEffect == EffectType.MixtureProvider && key == MixtureProviderBase.ContentPositionKey
                            ? null : frame.Fallback(field);
                        if (fallback is string { Length: 0 } && (field.FieldType.IsCollection() || field.FieldType.HasFlag(EffectArgumentFieldType.Any)))
                            fallback = null;
                        parameter = key == selectedKey || provider is EqualityComparisonNodeEffectProvider && (key is "A" or "B")
                            ? resolved : resolved ?? fallback;
                    }
                    // Preserve operand types for numeric comparison and overload selection.
                    if (!(provider is NumericComparisonNodeEffectProvider && (key is "A" or "B")
                        || provider is AdvancedMathEffectProvider && (key is "A" or "B" or "C")
                        || provider is LinearRangeFunctionNodeEffectProvider && key == LinearRangeFunctionNodeEffectProvider.InputKey))
                        parameter = EffectFieldTypes.ConvertInput(field.FieldType, parameter, false);
                    if (parameter is IHwAccelPicture hardwareParameter) frame.Track(hardwareParameter);
                    frame.Types.ValidateValue(provider, key, true, field, parameter, frame.Frame);
                    parameters[key] = activeEffects![0].Effect is IHwAccelPictureEffect && parameter is IPicture and not IHwAccelPicture
                        ? parameter : frame.Copy(parameter);
                    if (!string.IsNullOrEmpty(binding)) values[binding] = parameters[key];
                }
                if (activeEffects![0].Effect is not IHwAccelPictureEffect || value is not IPicture || value is IHwAccelPicture)
                    value = frame.Copy(value);
                var inputTypes = node.EvaluatorInputTypes;
                using var diagnostic = RenderFrameDiagnostics.Current?.Measure($"Provider {id} ({provider.GetType().Name})",
                    $"Provider ({provider.GetType().Name})");
                using var nodeScope = ValueProviderFrameContext.PushValues(values);
                foreach (var (effect, nodeProgress, effectIndex) in activeEffects!)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var effectTiming = RenderFrameDiagnostics.Current?.Measure(
                        $"Node effect {effect.Name} ({effect.Id}, {effect.GetType().Name})", $"Node effect ({effect.GetType().Name})");
                    if (frame.ProcessFromCanvas && effect.CanProcessFromCanvas && value is IPicture picture
                            && position.TargetWidth > 0 && position.TargetHeight > 0
                            && (picture.Width != position.TargetWidth || picture.Height != position.TargetHeight))
                    {
                        value = frame.Track(EffectPictureProcessing.Resize(picture, position.TargetWidth, position.TargetHeight, aspect));
                        if (!ReferencesParameter(parameters, picture)) frame.ReleaseDeviceInput(picture, value);
                    }
                    var effectInput = value;
                    IRenderContext.CurrentFrameBuffer = value as IPicture;
                    var outputTypes = provider.OutFields.Keys.ToDictionary(
                        outKey => outKey,
                        outKey => frame.Types.GetOutputType(provider, outKey),
                        StringComparer.Ordinal);
                    var outputContracts = provider.OutFields.Keys.ToDictionary(
                        outKey => outKey,
                        outKey => frame.Types.GetOutputContract(provider, outKey),
                        StringComparer.Ordinal);
                    var context = new EffectExecutionContext
                    {
                        Input = value, Parameters = parameters, Clip = frame.Clip, FrameIndex = frame.Frame,
                        AudioSampleIndex = frame.AudioOffset(), Progress = nodeProgress, ClipProgress = frame.Progress,
                        TargetWidth = width, TargetHeight = height, RelativeWidth = relativeWidth, RelativeHeight = relativeHeight,
                        CancellationToken = cancellationToken, InputTypes = inputTypes,
                        OutputTypes = outputTypes, OutputContracts = outputContracts,
                    };
                    object? computed;
                    object? Compute()
                    {
                    if (effect is IAudioMixture audioMixer)
                    {
                        if (parameters.GetValueOrDefault(AudioMixtureProviderBase.UpperInputKey) is not IAudioSamples<float> upperAudio
                            || parameters.GetValueOrDefault(AudioMixtureProviderBase.LowerInputKey) is not IAudioSamples<float> lowerAudio)
                            throw new InvalidOperationException($"Audio mixture {id} requires upper and lower audio.");
                        return audioMixer.Mix(upperAudio, lowerAudio);
                    }
                    if (effect is not IMixture mixer) return EffectPictureProcessing.Compute(effect, context, values);
                        if (parameters.GetValueOrDefault(MixtureProviderBase.UpperInputKey) is not IPicture upper
                            || parameters.GetValueOrDefault(MixtureProviderBase.LowerInputKey) is not IPicture lower)
                            throw new InvalidOperationException($"Mixture {id} requires upper and lower pictures.");
                        var upperPosition = parameters.GetValueOrDefault(MixtureProviderBase.ContentPositionKey) is ClipPositionTuple contentPosition
                            ? contentPosition : resolver.Resolve(node.Bindings.GetValueOrDefault(MixtureProviderBase.UpperInputKey)).Position;
                        var lowerPosition = resolver.Resolve(node.Bindings.GetValueOrDefault(MixtureProviderBase.LowerInputKey)).Position;
                        var pixelMode = frame.MixturePixelMode ?? lower.BitPerPixel;
                        position = new(0, 0, width, height, false);
                        if (mixer is ClassicOverlayMixture)
                        {
                            return EffectPictureProcessing.Mix(mixer, null,
                                [new MixtureLayer(lower, lowerPosition), new MixtureLayer(upper, upperPosition)],
                                pixelMode, width, height);
                        }
                        if (lowerPosition.TargetX != 0 || lowerPosition.TargetY != 0 || lower.Width != width || lower.Height != height
                            || lowerPosition.Rotation != 0 || lowerPosition.Opacity < 1f)
                        {
                            lower = frame.Track(EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, null,
                                [new MixtureLayer(lower, lowerPosition)], pixelMode, width, height));
                        }
                        return EffectPictureProcessing.Mix(mixer, lower, [new MixtureLayer(upper, upperPosition)], pixelMode, width, height);
                    }
                    computed = frame.Stage != EffectStage.SpeedVariance && effect is not (IMixture or IAudioMixture) && FrameHashContext.Current is { } hashes
                        ? hashes.ComputeEffect(effect, context, Compute, provider.IsDeterministic, provider, effectIndex)
                        : Compute();
                    if (effect is IMultipleOutputEffect || multiple && effect is IFullDynamicValueProviderEffect)
                    {
                        outputs = computed as IReadOnlyDictionary<string, object?>
                            ?? throw new InvalidOperationException($"Provider {id} returned no output map.");
                        foreach (var pictureOutput in outputs.Values.OfType<IPicture>()) frame.Track(pictureOutput);
                    }
                    if (effect is IClipPositionProvider or IContinuousClipPositionProvider)
                    {
                        position = position.Apply(computed is ClipPositionTuple pos ? pos
                            : throw new InvalidOperationException($"Position effect {effect.Id} did not return a position."));
                        value = position;
                        if (effect is IClipPositionProvider p) aspect &= p.PreserveAspectRatio;
                        if (effect is IContinuousClipPositionProvider cp) aspect &= cp.PreserveAspectRatio;
                    }
                    else value = computed;
                    if (value is IPicture rendered) frame.Track(rendered);
                    if (!ReferencesParameter(parameters, effectInput))
                        frame.ReleaseDeviceInput(effectInput, value, outputs);
                }
                foreach (var parameter in parameters.Values) frame.ReleaseDeviceInput(parameter, value, outputs);
            }
            if (multiple) DynamicEffectBindings.ValidateOutputValues(provider, outputs!, frame.Types, frame.Frame);
            else
            {
                var outputField = OutputField(provider);
                frame.Types.ValidateValue(provider, outputField.Id, false, outputField, value, frame.Frame);
            }
            if (activeCount > 0 && frame.AfterNode is not null)
            {
                object? observed = multiple ? outputs : value;
                if (outputs is not null && ContainsInactive(outputs))
                    observed = outputs.ToDictionary(p => p.Key,
                        p => ReferenceEquals(p.Value, EffectBranchState.Inactive) ? null : p.Value);
                frame.AfterNode(activeEffects![activeCount - 1].Effect, observed);
            }
            var result = new DynamicEffectValue(multiple ? null : value, position, aspect, outputs);
            if (outputs is not null)
                foreach (var (key, outputValue) in outputs)
                    ValueProviderFrameContext.Set(OutputSourceId(key),
                        ReferenceEquals(outputValue, EffectBranchState.Inactive) ? null : outputValue);
            else
            {
                ValueProviderFrameContext.Set(node.IdString, value);
                var outputField = OutputField(provider);
                if (!string.IsNullOrWhiteSpace(outputField.Id))
                    ValueProviderFrameContext.Set(OutputSourceId(outputField.Id), value);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EffectProviderFailure.Attach(ex, id);
            Logger.Log(ex, $"Compute effect provider {id} of clip {frame.Clip?.Id}, frame {frame.Frame}", this);
            throw;
        }
    }

    private static object? StaticValue(IEffectArgumentField field) =>
        field is StaticEffectArgumentField { Value: { } value } && value is not string { Length: 0 } ? value : null;

    private static bool ReferencesParameter(Dictionary<string, object?> parameters, object? value)
    {
        foreach (var parameter in parameters.Values)
            if (ReferenceEquals(parameter, value)) return true;
        return false;
    }

    private static bool ContainsInactive(IReadOnlyDictionary<string, object?> outputs)
    {
        foreach (var output in outputs.Values)
            if (ReferenceEquals(output, EffectBranchState.Inactive)) return true;
        return false;
    }

    private DynamicEffectValue MainInput(bool useDefault)
    {
        if (hasMainInput) return mainInput!;
        DynamicEffectValue input;
        try { input = resolver.Resolve(node.Bindings.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey)); }
        catch (Exception ex) when (useDefault && ex is not OperationCanceledException)
        {
            Logger.Log(ex, $"Resolve upstream of provider {id}; using default value, clip {frame.Clip?.Id}, frame {frame.Frame}", this);
            input = new(null, frame.InitialPosition, frame.PreserveAspect);
        }
        hasMainInput = true;
        return mainInput = input;
    }

    private bool ReadCondition(string key)
    {
        if (hasCondition && conditionKey == key) return conditionValue;
        var field = node.Fields[key];
        var input = resolver.Resolve(node.Bindings.GetValueOrDefault(key));
        var condition = frame.ReadCondition(node.Provider, key, field, input);
        if (frame.Stage != EffectStage.SpeedVariance && Logger.DiagnosticLogEnabled)
            Logger.LogDiagnostic($"Condition provider {id} selected {condition}, clip {frame.Clip?.Id}, frame {frame.Frame}.");
        conditionKey = key;
        conditionValue = condition;
        hasCondition = true;
        return condition;
    }
}
