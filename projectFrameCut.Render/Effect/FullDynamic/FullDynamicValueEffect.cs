using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

/// <summary>
/// Universal adapter that wraps any legacy <see cref="IEffect"/> (normal, continuous, multi-output,
/// mixture, audio mixture, vector, position, value provider) as a uniform <see cref="IFullDynamicValueProviderEffect"/>.
/// </summary>
internal class FullDynamicValueEffect(IEffect effect, string[]? rawInputs = null) : IFullDynamicValueProviderEffect, IDisposable
{
    public IEffect Inner { get; } = effect;
    public string TypeName => Inner.TypeName;
    public string FromPlugin => Inner.FromPlugin;
    public string Id { get => Inner.Id; set => Inner.Id = value; }
    public string Name { get => Inner.Name; set => Inner.Name = value; }
    public bool Enabled { get => Inner.Enabled; set => Inner.Enabled = value; }
    public int Index { get => Inner.Index; set => Inner.Index = value; }
    public int RelativeWidth { get => Inner.RelativeWidth; set => Inner.RelativeWidth = value; }
    public int RelativeHeight { get => Inner.RelativeHeight; set => Inner.RelativeHeight = value; }
    public string? BindedEffectProvidingSystemID { get => Inner.BindedEffectProvidingSystemID; set => Inner.BindedEffectProvidingSystemID = value; }
    public Dictionary<string, object> Parameters => Inner.Parameters;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsDeterministic => Inner.IsDeterministic;
    public bool IsFrameIndependent => Inner.IsFrameIndependent;
    public bool IsReorderable => false;
    public bool AcceptsHwAccelPictures => Inner.AcceptsHwAccelPictures;
    public void Initialize() => Inner.Initialize();
    public virtual IEffect WithParameters(Dictionary<string, object> parameters) => new FullDynamicValueEffect(Inner.WithParameters(parameters), rawInputs);
    public void Dispose() => (Inner as IDisposable)?.Dispose();

    protected static DynamicValueProviderEffectFieldDescriptor[] AllOutputsWith(
        EffectExecutionContext context,
        ValueProviderFieldPayload payload)
    {
        if (context.OutputTypes.Count == 0)
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.Any, payload)];
        var result = new DynamicValueProviderEffectFieldDescriptor[context.OutputTypes.Count];
        int i = 0;
        foreach (var (key, type) in context.OutputTypes)
            result[i++] = new(key, type, payload);
        return result;
    }

    public virtual DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        // Check for upstream failures or inactive branches on any required input.
        foreach (var input in inputs)
        {
            if (ValueProviderFieldPayloadHelper.IsFailed(input.Payload, out var failed))
                return AllOutputsWith(context, failed);
            if (ValueProviderFieldPayloadHelper.IsInactive(input.Payload, out var inactive)
                && inactive.Reason != DynamicValueProviderInactiveReason.Unconnected)
                return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive));
        }

        var parameters = new Dictionary<string, object?>(inputs.Length, StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            object? raw = ValueProviderFieldPayloadHelper.ToObject(input.Payload);
            var declaredType = context.InputTypes.TryGetValue(input.Key, out var t) ? t : input.Type;
            parameters[input.Key] = rawInputs?.Contains(input.Key) == true
                ? raw
                : EffectFieldTypes.ConvertInput(declaredType, raw, false);
        }

        var invocationContext = new EffectExecutionContext
        {
            Input = parameters.GetValueOrDefault(context.PrimaryInput),
            Parameters = parameters,
            InputTypes = context.InputTypes,
            OutputTypes = context.OutputTypes,
            OutputContracts = context.OutputContracts,
            Metadata = context.Metadata,
            PrimaryInput = context.PrimaryInput,
            Variables = context.Variables,
            NodeServices = context.NodeServices,
            Clip = context.Clip,
            FrameIndex = context.FrameIndex,
            AudioSampleIndex = context.AudioSampleIndex,
            Progress = context.Progress,
            ClipProgress = context.ClipProgress,
            TargetWidth = context.TargetWidth,
            TargetHeight = context.TargetHeight,
            RelativeWidth = context.RelativeWidth,
            RelativeHeight = context.RelativeHeight,
            CancellationToken = context.CancellationToken,
        };

        try
        {
            object? computed = context.NodeServices is not null
                ? context.NodeServices.ComputeEffect(Inner, invocationContext)
                : EffectPictureProcessing.Compute(Inner, invocationContext);

            if (ReferenceEquals(computed, EffectBranchState.Inactive))
                return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet));

            if (computed is IReadOnlyDictionary<string, object?> outputs)
            {
                var result = new DynamicValueProviderEffectFieldDescriptor[context.OutputTypes.Count > 0 ? context.OutputTypes.Count : outputs.Count];
                int i = 0;
                if (context.OutputTypes.Count > 0)
                {
                    foreach (var (key, type) in context.OutputTypes)
                    {
                        if (!outputs.TryGetValue(key, out var val))
                            result[i++] = new(key, type, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput));
                        else if (ReferenceEquals(val, EffectBranchState.Inactive))
                            result[i++] = new(key, type, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet));
                        else
                            result[i++] = new(key, type, ValueProviderFieldPayloadHelper.FromObject(val, DynamicValueProviderInactiveReason.NullOutput));
                    }
                }
                else
                {
                    foreach (var (key, val) in outputs)
                    {
                        var payload = ReferenceEquals(val, EffectBranchState.Inactive)
                            ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet)
                            : ValueProviderFieldPayloadHelper.FromObject(val, DynamicValueProviderInactiveReason.NullOutput);
                        result[i++] = new(key, EffectFieldTypes.InferValueType(val), payload);
                    }
                }
                return result;
            }

            string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
            var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectFieldTypes.InferValueType(computed));
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.FromObject(computed, DynamicValueProviderInactiveReason.NullOutput))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DynamicCalculationLimitException)
        {
            return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Failed(ex));
        }
    }
}

internal sealed class FullDynamicSelectionEffect(IEffect effect, bool fallback) : FullDynamicValueEffect(effect)
{
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new FullDynamicSelectionEffect(Inner.WithParameters(parameters), fallback);

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Any);

        if (fallback)
        {
            // IsUpstreamAvailableOrDefault: use primary input if available (not inactive, not failed); otherwise use DefaultValue.
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, context.PrimaryInput, out var primary)
                && !ValueProviderFieldPayloadHelper.IsFailed(primary.Payload)
                && !ValueProviderFieldPayloadHelper.IsInactive(primary.Payload))
            {
                return [new(outKey, outType, primary.Payload)];
            }
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, "DefaultValue", out var def))
                return [new(outKey, outType, def.Payload)];
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected))];
        }

        // IfConditionNode: evaluate Condition, then select TrueValue or FalseValue (ignoring inactive/failed on the unselected branch).
        if (!ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Condition", out var condInput))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected))];
        if (ValueProviderFieldPayloadHelper.IsFailed(condInput.Payload, out var condFailed))
            return [new(outKey, outType, condFailed)];
        if (ValueProviderFieldPayloadHelper.IsInactive(condInput.Payload))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];

        bool condition = condInput.Payload.Value is true;
        string selectedKey = condition ? "TrueValue" : "FalseValue";
        if (!ValueProviderFieldPayloadHelper.TryFindInput(inputs, selectedKey, out var selected))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected))];
        if (ValueProviderFieldPayloadHelper.IsInactive(selected.Payload, out var selInactive)
            && selInactive.Reason == DynamicValueProviderInactiveReason.Unconnected)
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput))];
        return [new(outKey, outType, selected.Payload)];
    }
}

internal sealed class FullDynamicConditionEffect(IEffect effect, bool loop) : FullDynamicValueEffect(effect), IFullDynamicSchedulingEffect
{
    public FullDynamicFeedback? Feedback => loop ? new("StartValue", "LoopInput", "Condition", "LoopOutput", "ExitOutput") : null;
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new FullDynamicConditionEffect(Inner.WithParameters(parameters), loop);

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string primaryKey = loop ? "StartValue" : context.PrimaryInput;
        if (!ValueProviderFieldPayloadHelper.TryFindInput(inputs, primaryKey, out var dataInput)
            && !ValueProviderFieldPayloadHelper.TryFindInput(inputs, context.PrimaryInput, out dataInput))
            return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected));
        if (!ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Condition", out var condInput))
            return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected));

        if (ValueProviderFieldPayloadHelper.IsFailed(condInput.Payload, out var condFailed))
            return AllOutputsWith(context, condFailed);
        if (ValueProviderFieldPayloadHelper.IsFailed(dataInput.Payload, out var dataFailed))
            return AllOutputsWith(context, dataFailed);
        if (ValueProviderFieldPayloadHelper.IsInactive(condInput.Payload) || ValueProviderFieldPayloadHelper.IsInactive(dataInput.Payload))
            return AllOutputsWith(context, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive));

        bool condition = condInput.Payload.Value is true;
        string selectedPort = loop ? (condition ? "LoopOutput" : "ExitOutput") : (condition ? "True" : "False");
        var result = new DynamicValueProviderEffectFieldDescriptor[context.OutputTypes.Count];
        int i = 0;
        foreach (var (key, type) in context.OutputTypes)
        {
            result[i++] = key == selectedPort
                ? new(key, type, dataInput.Payload)
                : new(key, type, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet));
        }
        return result;
    }
}

internal sealed class FullDynamicVariableEffect(IEffect effect, bool write) : FullDynamicValueEffect(effect), IFullDynamicSchedulingEffect
{
    public bool HasSideEffects => write;
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new FullDynamicVariableEffect(Inner.WithParameters(parameters), write);

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Any);
        if (!Guid.TryParse(context.Metadata.GetValueOrDefault("VariableId")?.ToString(), out var varId))
            varId = Guid.TryParse(BindedEffectProvidingSystemID, out var parsed) ? parsed : Guid.Empty;

        var variables = context.Variables;
        if (!write)
        {
            if (variables is not null && variables.TryGetValue(varId, out var existing))
                return [new(outKey, outType, existing)];
            object? initialRaw = ValueProviderFieldPayloadHelper.TryFindInput(inputs, "InitialValue", out var initInput)
                ? ValueProviderFieldPayloadHelper.ToObject(initInput.Payload)
                : null;
            var converted = EffectVariableProvider.ConvertValue(outType, initialRaw);
            var payload = ValueProviderFieldPayloadHelper.FromObject(converted, DynamicValueProviderInactiveReason.NullOutput);
            if (variables is not null) variables[varId] = payload;
            return [new(outKey, outType, payload)];
        }

        // Write: if input is inactive or failed, do NOT mutate the variable.
        if (!ValueProviderFieldPayloadHelper.TryFindInput(inputs, context.PrimaryInput, out var writeInput))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected))];
        if (ValueProviderFieldPayloadHelper.IsFailed(writeInput.Payload, out var failed))
            return [new(outKey, outType, failed)];
        if (ValueProviderFieldPayloadHelper.IsInactive(writeInput.Payload))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];

        var writtenObj = EffectVariableProvider.ConvertValue(outType, ValueProviderFieldPayloadHelper.ToObject(writeInput.Payload));
        var writtenPayload = ValueProviderFieldPayloadHelper.FromObject(writtenObj, DynamicValueProviderInactiveReason.NullOutput);
        if (variables is not null) variables[varId] = writtenPayload;
        return [new(outKey, outType, writtenPayload)];
    }
}

/// <summary>Uniform node wrapper for source providers (MixtureSourceProvider, AudioMixtureSourceProvider, ClipValueEndpoint import).</summary>
internal sealed class FullDynamicSourceNodeEffect(IEffectProvider provider) : IFullDynamicValueProviderEffect
{
    public string TypeName => provider.TypeName;
    public string FromPlugin => provider.FromPlugin;
    public string Id { get; set; } = provider.Id.ToString();
    public string Name { get; set; } = provider.Name;
    public bool Enabled { get => provider.Enabled; set { } }
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public bool IsDeterministic => provider.IsDeterministic;
    public bool IsFrameIndependent => provider.IsFrameIndependent;
    public string? BindedEffectProvidingSystemID { get; set; } = provider.Id.ToString();
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public Dictionary<string, object> Parameters { get; } = [];
    public IEffect WithParameters(Dictionary<string, object> parameters) => this;
    public void Initialize() { }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Any);
        var services = context.NodeServices ?? throw new InvalidOperationException("Pipeline runtime services are required.");
        try
        {
            if (provider is MixtureSourceProvider mixtureSource)
            {
                if (mixtureSource.IsUnder)
                {
                    services.UpdatePosition(new(0, 0, context.TargetWidth, context.TargetHeight, false), false);
                    return [new(outKey, outType, services.ReadUnderPicture())];
                }
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.FromObject(services.ReadSourcePicture()))];
            }
            if (provider is AudioMixtureSourceProvider audioSource)
            {
                var audio = audioSource.IsUnder ? services.ReadUnderAudio() : services.ReadSourceAudio();
                return [new(outKey, outType, audio)];
            }
            if (provider is IClipValueEndpointProvider { IsExport: false } endpoint)
            {
                object? val = services.ReadClipValueEndpoint(endpoint);
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.FromObject(val, DynamicValueProviderInactiveReason.NullOutput))];
            }
            // Export endpoint or pass-through source: forward primary input.
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, context.PrimaryInput, out var primary))
                return [new(outKey, outType, primary.Payload)];
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DynamicCalculationLimitException)
        {
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(ex))];
        }
    }
}

/// <summary>Uniform node wrapper for <see cref="ISpeedVarianceProvider"/> nodes in <see cref="EffectStage.SpeedVariance"/>.</summary>
internal sealed class FullDynamicSpeedVarianceEffect(ISpeedVarianceProvider speed) : IFullDynamicValueProviderEffect, IDisposable
{
    public ISpeedVarianceProvider Speed => speed;
    public string TypeName => speed.TypeName;
    public string FromPlugin => speed.FromPlugin;
    public string Id { get => speed.Id; set => speed.Id = value; }
    public string Name { get => speed.Name; set => speed.Name = value; }
    public bool Enabled { get => speed.Enabled; set => speed.Enabled = value; }
    public int Index { get => speed.Index; set => speed.Index = value; }
    public int RelativeWidth { get => speed.RelativeWidth; set => speed.RelativeWidth = value; }
    public int RelativeHeight { get => speed.RelativeHeight; set => speed.RelativeHeight = value; }
    public bool IsReorderable => false;
    public bool IsDeterministic => speed.IsDeterministic;
    public bool IsFrameIndependent => speed.IsFrameIndependent;
    public string? BindedEffectProvidingSystemID { get => speed.BindedEffectProvidingSystemID; set => speed.BindedEffectProvidingSystemID = value; }
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public Dictionary<string, object> Parameters => speed.Parameters;
    public IEffect WithParameters(Dictionary<string, object> parameters) => new FullDynamicSpeedVarianceEffect((ISpeedVarianceProvider)speed.WithParameters(parameters));
    public void Initialize() => speed.Initialize();
    public void Dispose() => (speed as IDisposable)?.Dispose();

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.SpeedVariance);
        ISpeedVarianceProvider? upstream = null;
        if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, context.PrimaryInput, out var primary))
        {
            if (ValueProviderFieldPayloadHelper.IsFailed(primary.Payload, out var failed))
                return [new(outKey, outType, failed)];
            if (ValueProviderFieldPayloadHelper.IsInactive(primary.Payload, out var inactive)
                && inactive.Reason != DynamicValueProviderInactiveReason.Unconnected)
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];
            upstream = primary.Payload.Value as ISpeedVarianceProvider;
        }
        var composed = upstream is null or SpeedVarianceStage.InputProvider ? speed : SpeedVarianceComposition.Compose(speed, upstream);
        return [new(outKey, outType, composed)];
    }
}

/// <summary>Chains multiple <see cref="IFullDynamicValueProviderEffect"/> instances built by one provider sequentially.</summary>
internal sealed class FullDynamicChainEffect(IFullDynamicValueProviderEffect[] stages, IEffect[] rawEffects) : IFullDynamicValueProviderEffect, IDisposable
{
    public IFullDynamicValueProviderEffect[] Stages => stages;
    public IEffect[] RawEffects => rawEffects;
    public string TypeName => stages[^1].TypeName;
    public string FromPlugin => stages[^1].FromPlugin;
    public string Id { get => stages[^1].Id; set => stages[^1].Id = value; }
    public string Name { get => stages[^1].Name; set => stages[^1].Name = value; }
    public bool Enabled { get => stages[^1].Enabled; set => stages[^1].Enabled = value; }
    public int Index { get => stages[0].Index; set => stages[0].Index = value; }
    public int RelativeWidth { get => stages[^1].RelativeWidth; set => stages[^1].RelativeWidth = value; }
    public int RelativeHeight { get => stages[^1].RelativeHeight; set => stages[^1].RelativeHeight = value; }
    public bool IsReorderable => false;
    public bool IsDeterministic => stages.All(s => s.IsDeterministic);
    public bool IsFrameIndependent => stages.All(s => s.IsFrameIndependent);
    public string? BindedEffectProvidingSystemID { get => stages[^1].BindedEffectProvidingSystemID; set => stages[^1].BindedEffectProvidingSystemID = value; }
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public Dictionary<string, object> Parameters => stages[^1].Parameters;
    public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException();
    public void Initialize() { foreach (var s in stages) s.Initialize(); }
    public void Dispose() { foreach (var s in stages.OfType<IDisposable>()) s.Dispose(); }

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        var currentInputs = inputs;
        DynamicValueProviderEffectFieldDescriptor[] lastOutputs = [];
        for (int i = 0; i < stages.Length; i++)
        {
            lastOutputs = stages[i].Evaluate(context, currentInputs);
            if (i + 1 < stages.Length)
            {
                if (lastOutputs.Length == 0)
                    return lastOutputs;
                var nextInputs = new DynamicValueProviderEffectFieldDescriptor[currentInputs.Length];
                bool replaced = false;
                for (int j = 0; j < currentInputs.Length; j++)
                {
                    if (currentInputs[j].Key == context.PrimaryInput)
                    {
                        nextInputs[j] = new(context.PrimaryInput, lastOutputs[0].Type, lastOutputs[0].Payload);
                        replaced = true;
                    }
                    else nextInputs[j] = currentInputs[j];
                }
                currentInputs = replaced ? nextInputs : [.. currentInputs, new(context.PrimaryInput, lastOutputs[0].Type, lastOutputs[0].Payload)];
            }
        }
        return lastOutputs;
    }
}
