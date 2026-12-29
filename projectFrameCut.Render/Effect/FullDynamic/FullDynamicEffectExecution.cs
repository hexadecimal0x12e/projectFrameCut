using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

internal readonly record struct FullDynamicSlotResult(
    ValueProviderFieldPayload Payload,
    ClipPositionTuple Position,
    bool PreserveAspect)
{
    public static FullDynamicSlotResult FromValue(object? value, ClipPositionTuple position, bool preserveAspect,
        DynamicValueProviderInactiveReason nullReason = DynamicValueProviderInactiveReason.NullOutput) =>
        new(ValueProviderFieldPayloadHelper.FromObject(value, nullReason), position, preserveAspect);
}

internal sealed class FullDynamicEffectExecution : IDisposable
{
    private readonly FullDynamicEffectPipeline pipeline;
    private readonly EffectExecutionContext frame;
    private readonly object source;
    private readonly IPicture? underPicture;
    private readonly IAudioSamples<float>? underAudio;
    private readonly ClipPositionTuple initialPosition;
    private readonly bool preserveAspect;
    private readonly bool processFromCanvas;
    private readonly IPicture.PicturePixelMode? pixelMode;
    private readonly Action<IEffect, object?>? observer;
    private readonly Action<Guid> countStep;
    private readonly IReadOnlyDictionary<string, object?>? initializedParameters;
    private readonly Dictionary<(int NodeIndex, string OutputKey), FullDynamicSlotResult> outputs = [];
    private readonly Dictionary<Guid, ValueProviderFieldPayload> variables = [];
    private IPicture? sourcePicture;
    private IAudioSamples<float>? audio;
    public HashSet<IPicture> Pictures { get; } = new(ReferenceEqualityComparer.Instance);

    public FullDynamicEffectExecution(FullDynamicEffectPipeline pipeline, EffectExecutionContext frame, object source,
        ClipPositionTuple initialPosition, bool preserveAspect, bool processFromCanvas,
        IPicture? underPicture, IPicture.PicturePixelMode? pixelMode, Action<IEffect, object?>? observer,
        IReadOnlyDictionary<string, object?>? initializedParameters = null, IAudioSamples<float>? underAudio = null)
    {
        this.pipeline = pipeline;
        this.frame = frame;
        this.source = source;
        this.initialPosition = initialPosition;
        this.preserveAspect = preserveAspect;
        this.processFromCanvas = processFromCanvas;
        this.underPicture = underPicture;
        this.underAudio = underAudio;
        this.pixelMode = pixelMode;
        this.observer = observer;
        this.initializedParameters = initializedParameters;
        countStep = DynamicEffectCalculation.CreateCounter(frame.Clip, frame.FrameIndex, pipeline.Stage, DynamicEffectCalculation.MaxSteps);
    }

    public object ReadPicture() => source is IPicture or VectorPicture ? source : sourcePicture ??= Track(
        frame.Clip?.GetFrameRelativeToStartPointOfSource(frame.Clip.GetRelativeFrameIndex(frame.FrameIndex) ?? 0,
            frame.TargetWidth, frame.TargetHeight, IPicture.PicturePixelMode.Float16Picture)
        ?? throw new InvalidOperationException("A clip is required to read the source picture."));

    internal Func<IAudioSamples<float>, IAudioSamples<float>>? GenerateAudio { get; set; }
    public IAudioSamples<float> ReadAudio() => audio ??= GenerateAudio?.Invoke(ReadRawAudio()) ?? ReadRawAudio();

    internal IAudioSamples<float> ReadRawAudio() => source as IAudioSamples<float>
        ?? EffectProcessing.CurrentAudioSource?.ReadClipFrame(frame.Clip!, frame.FrameIndex, frame.CancellationToken)
        ?? new FloatAudioSamples { Channels = [[], []], SampleCount = 0, SamplePerSecond = 48000 };

    public IPicture Track(IPicture picture)
    {
        if (!ReferenceEquals(picture, source) && !ReferenceEquals(picture, underPicture)) Pictures.Add(picture);
        return picture;
    }

    private ValueProviderFieldPayload CopyIfNeeded(ValueProviderFieldPayload payload, bool forceCopy)
    {
        if (!forceCopy) return payload;
        if (payload.Value is IPicture picture) return Track(EffectPictureProcessing.Copy(picture));
        if (payload.Value is VectorPicture vector) return VectorPictureEffectProcessing.Copy(vector);
        if (payload.Value is ValueProviderFieldPayload[] array)
        {
            var copy = new ValueProviderFieldPayload[array.Length];
            for (int i = 0; i < array.Length; i++) copy[i] = CopyIfNeeded(array[i], true);
            return copy;
        }
        if (payload.Value is Dictionary<string, ValueProviderFieldPayload> dict)
        {
            var copy = new Dictionary<string, ValueProviderFieldPayload>(dict.Count, StringComparer.Ordinal);
            foreach (var (k, v) in dict) copy[k] = CopyIfNeeded(v, true);
            return copy;
        }
        return payload;
    }

    private void TrackPayloadPictures(ValueProviderFieldPayload payload)
    {
        if (payload.Value is IPicture pic) Track(pic);
        else if (payload.Value is ValueProviderFieldPayload[] array)
        {
            for (int i = 0; i < array.Length; i++) TrackPayloadPictures(array[i]);
        }
        else if (payload.Value is Dictionary<string, ValueProviderFieldPayload> dict)
        {
            foreach (var v in dict.Values) TrackPayloadPictures(v);
        }
    }

    private static void CollectPayloadPictures(ValueProviderFieldPayload payload, HashSet<IPicture> retained)
    {
        if (payload.Value is IPicture pic) retained.Add(pic);
        else if (payload.Value is ValueProviderFieldPayload[] array)
        {
            for (int i = 0; i < array.Length; i++) CollectPayloadPictures(array[i], retained);
        }
        else if (payload.Value is Dictionary<string, ValueProviderFieldPayload> dict)
        {
            foreach (var v in dict.Values) CollectPayloadPictures(v, retained);
        }
    }

    /// <summary>Executes all compiled pipeline steps sequentially in topological order.</summary>
    public void ExecutePipeline() => ExecuteSteps(pipeline.Steps);

    private void ExecuteSteps(ReadOnlySpan<FullDynamicExecutionStep> steps)
    {
        for (int i = 0; i < steps.Length; i++)
        {
            frame.CancellationToken.ThrowIfCancellationRequested();
            switch (steps[i])
            {
                case FullDynamicNodeStep nodeStep:
                    ExecuteNode(nodeStep.Node);
                    break;
                case FullDynamicLoopStep loopStep:
                    ExecuteLoop(loopStep);
                    break;
            }
        }
    }

    private void ExecuteNode(FullDynamicEffectNode node, Dictionary<string, FullDynamicSlotResult>? inputOverrides = null)
    {
        frame.CancellationToken.ThrowIfCancellationRequested();
        countStep(node.State.Id);

        // 1. Gather all inputs uniformly from pre-compiled bindings (or loop overrides).
        var inputSlots = new Dictionary<string, FullDynamicSlotResult>(node.InputBindings.Length, StringComparer.Ordinal);
        var inputDescriptors = new DynamicValueProviderEffectFieldDescriptor[node.InputBindings.Length];
        var currentPosition = initialPosition;
        bool currentPreserveAspect = preserveAspect;

        for (int i = 0; i < node.InputBindings.Length; i++)
        {
            var binding = node.InputBindings[i];
            FullDynamicSlotResult slot;
            if (inputOverrides is not null && inputOverrides.TryGetValue(binding.Key, out var overridden))
                slot = overridden;
            else
                slot = ResolveInputBinding(node, binding);

            if (!ValueProviderFieldPayloadHelper.IsFailed(slot.Payload)
                && !ValueProviderFieldPayloadHelper.IsInactive(slot.Payload))
            {
                if (binding.FieldType.IsArray()
                    && slot.Payload.Value is not ValueProviderFieldPayload[]
                    and not Func<int, ValueProviderFieldPayload>)
                    slot = slot with { Payload = ValueProviderFieldPayloadHelper.WrapAsArray(slot.Payload) };

                var fieldDesc = node.State.Fields.GetValueOrDefault(binding.Key);
                if (fieldDesc is not null)
                {
                    try
                    {
                        pipeline.Types.ValidateValue(node.Provider, binding.Key, true, fieldDesc,
                            ValueProviderFieldPayloadHelper.ToObject(slot.Payload), frame.FrameIndex);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        EffectProviderFailure.Attach(ex, node.State.Id, binding.Key);
                        slot = new(ValueProviderFieldPayloadHelper.Failed(ex), slot.Position, slot.PreserveAspect);
                    }
                }
                if (slot.Payload.Value is IPicture or VectorPicture)
                {
                    currentPosition = slot.Position;
                    currentPreserveAspect = slot.PreserveAspect;
                }
            }

            inputSlots[binding.Key] = slot;
            inputDescriptors[i] = new(binding.Key, binding.FieldType, slot.Payload);
        }

        // 2. Handle disabled or out-of-scope nodes uniformly.
        if (!node.State.Enabled || (node.Effects.Length > 0 && !IsActive(node.Effects[^1])))
        {
            var reason = node.State.Enabled ? DynamicValueProviderInactiveReason.OutOfScope : DynamicValueProviderInactiveReason.Disabled;
            if (node.OutputTypes.Count == 1 && inputSlots.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var passThrough))
            {
                string soleKey = node.OutputTypes.Keys.First();
                outputs[(node.NodeIndex, soleKey)] = passThrough;
            }
            else
            {
                var inactive = new FullDynamicSlotResult(ValueProviderFieldPayloadHelper.Inactive(reason), currentPosition, currentPreserveAspect);
                foreach (var outKey in node.OutputTypes.Keys) outputs[(node.NodeIndex, outKey)] = inactive;
            }
            return;
        }

        // 3. Execute Evaluate(context, inputs) once for this node.
        var runtimeServices = new NodeRuntimeServices(this, node, inputSlots, currentPosition, currentPreserveAspect);
        var effectFrame = node.Effects.Length > 0 && node.Effects[^1] is IContinuousEffect && frame.Clip is not null
            ? FrameFor(node.Effects[^1]) : frame;
        var context = new EffectExecutionContext
        {
            Clip = effectFrame.Clip,
            FrameIndex = effectFrame.FrameIndex,
            AudioSampleIndex = effectFrame.AudioSampleIndex,
            Progress = effectFrame.Progress,
            ClipProgress = effectFrame.ClipProgress,
            TargetWidth = effectFrame.TargetWidth,
            TargetHeight = effectFrame.TargetHeight,
            RelativeWidth = effectFrame.RelativeWidth,
            RelativeHeight = effectFrame.RelativeHeight,
            CancellationToken = effectFrame.CancellationToken,
            InputTypes = node.InputTypes,
            OutputTypes = node.OutputTypes,
            OutputContracts = node.OutputContracts,
            Metadata = node.State.Metadata,
            Variables = variables,
            NodeServices = runtimeServices,
        };

        DynamicValueProviderEffectFieldDescriptor[] evaluated;
        try
        {
            evaluated = node.Computation.Evaluate(context, inputDescriptors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DynamicCalculationLimitException)
        {
            EffectProviderFailure.Attach(ex, node.State.Id);
            var failedSlot = new FullDynamicSlotResult(ValueProviderFieldPayloadHelper.Failed(ex), runtimeServices.Position, runtimeServices.PreserveAspect);
            foreach (var outKey in node.OutputTypes.Keys) outputs[(node.NodeIndex, outKey)] = failedSlot;
            return;
        }

        // 4. Store every returned output descriptor into the output slot table.
        Dictionary<string, object?>? multiObserved = observer is not null && node.OutputTypes.Count > 1 ? new(StringComparer.Ordinal) : null;
        object? singleObserved = null;
        foreach (var outDesc in evaluated)
        {
            var payload = outDesc.Payload;
            TrackPayloadPictures(payload);
            if (!ValueProviderFieldPayloadHelper.IsFailed(payload)
                && !ValueProviderFieldPayloadHelper.IsInactive(payload)
                && node.State.Outputs.TryGetValue(outDesc.Key, out var outMeta))
            {
                try
                {
                    pipeline.Types.ValidateValue(node.Provider, outDesc.Key, false, outMeta,
                        ValueProviderFieldPayloadHelper.ToObject(payload), frame.FrameIndex);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EffectProviderFailure.Attach(ex, node.State.Id, outDesc.Key);
                    payload = ValueProviderFieldPayloadHelper.Failed(ex);
                }
            }
            outputs[(node.NodeIndex, outDesc.Key)] = new(payload, runtimeServices.Position, runtimeServices.PreserveAspect);
            if (observer is not null)
            {
                object? obj = ValueProviderFieldPayloadHelper.ToObject(payload);
                if (multiObserved is not null) multiObserved[outDesc.Key] = obj;
                else singleObserved = obj;
            }
        }
        // Fill any declared outputs that were omitted with Inactive(NullOutput).
        foreach (var outKey in node.OutputTypes.Keys)
        {
            if (!outputs.ContainsKey((node.NodeIndex, outKey)))
                outputs[(node.NodeIndex, outKey)] = new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput),
                    runtimeServices.Position, runtimeServices.PreserveAspect);
        }

        if (observer is not null && node.Effects.Length > 0)
        {
            if (!(node.Effects[^1] is CustomToSpeedVarianceEffect))
                observer.Invoke(node.Effects[^1], multiObserved is not null ? multiObserved : singleObserved);
        }
    }

    private void ExecuteLoop(FullDynamicLoopStep loopStep)
    {
        var node = loopStep.LoopNode;
        var feedback = loopStep.Feedback;
        var startBinding = node.InputBindings.First(b => b.Key == feedback.StartInput);
        var current = ResolveInputBinding(node, startBinding);

        if (!node.State.Enabled)
        {
            var inactive = new FullDynamicSlotResult(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Disabled),
                current.Position, current.PreserveAspect);
            outputs[(node.NodeIndex, feedback.BodyOutput)] = inactive;
            outputs[(node.NodeIndex, feedback.ExitOutput)] = inactive;
            return;
        }

        var feedbackBinding = node.InputBindings.First(b => b.Key == feedback.FeedbackInput);
        while (!ValueProviderFieldPayloadHelper.IsFailed(current.Payload)
            && !ValueProviderFieldPayloadHelper.IsInactive(current.Payload))
        {
            frame.CancellationToken.ThrowIfCancellationRequested();
            countStep(node.State.Id);

            // Seed loop outputs for this iteration so body nodes see current value on BodyOutput.
            outputs[(node.NodeIndex, feedback.BodyOutput)] = current;
            outputs[(node.NodeIndex, feedback.ExitOutput)] = new(
                ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet),
                current.Position, current.PreserveAspect);

            // Re-evaluate loop condition subgraph (e.g., variable reads / comparisons that depend on loop-mutated variables).
            if (loopStep.ConditionSteps.Length > 0)
                ExecuteSteps(loopStep.ConditionSteps);

            // Evaluate the loop condition by executing the loop node with StartValue overridden to current.
            var overrides = new Dictionary<string, FullDynamicSlotResult>(StringComparer.Ordinal)
            {
                [feedback.StartInput] = current,
                [EffectProviderAnchorExtensions.InputKey] = current,
            };
            ExecuteNode(node, overrides);

            var exitSlot = outputs[(node.NodeIndex, feedback.ExitOutput)];
            if (ValueProviderFieldPayloadHelper.IsFailed(exitSlot.Payload))
                return;
            if (!ValueProviderFieldPayloadHelper.IsInactive(exitSlot.Payload))
            {
                // Exit condition met!
                outputs[(node.NodeIndex, feedback.BodyOutput)] = new(
                    ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet),
                    exitSlot.Position, exitSlot.PreserveAspect);
                return;
            }

            // Execute loop body steps sequentially in topological order.
            ExecuteSteps(loopStep.BodySteps);

            // Read feedback input for the next iteration.
            current = ResolveInputBinding(node, feedbackBinding);
            ReleaseUnusedLoopPictures(current);
        }

        // Propagate inactive/failed state to both outputs.
        outputs[(node.NodeIndex, feedback.BodyOutput)] = current;
        outputs[(node.NodeIndex, feedback.ExitOutput)] = current;
    }

    private FullDynamicSlotResult ResolveInputBinding(FullDynamicEffectNode consumer, FullDynamicInputBinding binding)
    {
        if (binding.RawBinding is not null && initializedParameters?.TryGetValue(binding.RawBinding, out var initialized) == true)
            return FullDynamicSlotResult.FromValue(initialized, initialPosition, preserveAspect);

        switch (binding.Kind)
        {
            case FullDynamicInputSourceKind.Static:
                return FullDynamicSlotResult.FromValue(binding.StaticValue, initialPosition, preserveAspect,
                    DynamicValueProviderInactiveReason.Unconnected);
            case FullDynamicInputSourceKind.InputAnchor:
                if (pipeline.Stage == EffectStage.Render && EmptySourceMigration.IsEmptyVideoSource(frame.Clip))
                    return new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected),
                        initialPosition, preserveAspect);
                return FullDynamicSlotResult.FromValue(pipeline.Stage == EffectStage.SpeedVariance ? source : ReadPicture(),
                    initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.ClipPosition:
                return FullDynamicSlotResult.FromValue(initialPosition, initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.ClipAudio:
                if (pipeline.Stage == EffectStage.Render && EmptySourceMigration.IsEmptyAudioSource(frame.Clip))
                    return new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected),
                        initialPosition, preserveAspect);
                return FullDynamicSlotResult.FromValue(ReadAudio(), initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.BuiltIn:
                return FullDynamicSlotResult.FromValue(ValueProviderFrameContext.Get(binding.RawBinding!), initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.ContentSource:
                return FullDynamicSlotResult.FromValue(source, initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.ClipArgument:
                if (ClipArgumentBinding.TryReadOutput(frame.Clip, frame.FrameIndex, binding.RawBinding!, out var parameter))
                    return FullDynamicSlotResult.FromValue(parameter, initialPosition, preserveAspect);
                return new(ValueProviderFieldPayloadHelper.Failed(
                    new InvalidOperationException($"Source {binding.RawBinding} is unavailable in {pipeline.Stage}.")),
                    initialPosition, preserveAspect);
            case FullDynamicInputSourceKind.UpstreamNode:
                var slotKey = (binding.UpstreamNodeIndex, binding.UpstreamOutputKey!);
                if (!outputs.TryGetValue(slotKey, out var upstream))
                    return new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected),
                        initialPosition, preserveAspect);
                bool needsCopy = pipeline.FanOutCounts.GetValueOrDefault(slotKey) > 1;
                return upstream with { Payload = CopyIfNeeded(upstream.Payload, needsCopy) };
            default:
                return new(ValueProviderFieldPayloadHelper.Failed(
                    new InvalidOperationException($"Source {binding.RawBinding} is unavailable in {pipeline.Stage}.")),
                    initialPosition, preserveAspect);
        }
    }

    public FullDynamicSlotResult ReadBinding(string? binding)
    {
        if (binding is not null && initializedParameters?.TryGetValue(binding, out var initialized) == true)
            return FullDynamicSlotResult.FromValue(initialized, initialPosition, preserveAspect);
        if (binding == IEffectProvider.InputAnchorGUID.ToString())
            return pipeline.Stage == EffectStage.Render && EmptySourceMigration.IsEmptyVideoSource(frame.Clip)
                ? new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected), initialPosition, preserveAspect)
                : FullDynamicSlotResult.FromValue(pipeline.Stage == EffectStage.SpeedVariance ? source : ReadPicture(), initialPosition, preserveAspect);
        if (binding == ValueProviderFrameContext.ClipPositionProviderId)
            return FullDynamicSlotResult.FromValue(initialPosition, initialPosition, preserveAspect);
        if (binding == ValueProviderFrameContext.ClipAudioProviderId)
            return pipeline.Stage == EffectStage.Render && EmptySourceMigration.IsEmptyAudioSource(frame.Clip)
                ? new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected), initialPosition, preserveAspect)
                : FullDynamicSlotResult.FromValue(ReadAudio(), initialPosition, preserveAspect);
        if (binding is not null && ValueProviderFrameContext.IsBuiltInSource(binding))
            return FullDynamicSlotResult.FromValue(ValueProviderFrameContext.Get(binding), initialPosition, preserveAspect);
        if (binding is null || !pipeline.TryResolveSource(binding, out var id, out var port))
            return new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected), initialPosition, preserveAspect);
        if (!pipeline.Nodes.TryGetValue(id, out var node))
        {
            if (ClipArgumentBinding.TryReadOutput(frame.Clip, frame.FrameIndex, binding, out var parameter))
                return FullDynamicSlotResult.FromValue(parameter, initialPosition, preserveAspect);
            return pipeline.ContentSources.Contains(id)
                ? FullDynamicSlotResult.FromValue(source, initialPosition, preserveAspect)
                : new(ValueProviderFieldPayloadHelper.Failed(new InvalidOperationException($"Source {binding} is unavailable in {pipeline.Stage}.")),
                    initialPosition, preserveAspect);
        }
        port ??= node.OutputTypes.Count == 1 ? node.OutputTypes.Keys.First()
            : throw new InvalidOperationException($"Source {binding} requires an output port.");
        return outputs.TryGetValue((node.NodeIndex, port), out var slot)
            ? slot
            : new(ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected), initialPosition, preserveAspect);
    }

    public static object? Require(FullDynamicSlotResult slot)
    {
        if (ValueProviderFieldPayloadHelper.IsFailed(slot.Payload, out var failed))
        {
            if (failed.Exception is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.Exception).Throw();
            throw new InvalidOperationException(failed.Message);
        }
        return ValueProviderFieldPayloadHelper.ToObject(slot.Payload);
    }

    private bool IsActive(IEffect effect)
    {
        if (effect is IVectorPictureEffect) return true;
        if (effect is IAudioContinuousEffect audioEffect && (audioEffect.StartPoint != 0 || audioEffect.EndPoint != 0))
        {
            int length = (source as IAudioSamples)?.SampleCount ?? 1;
            if (frame.AudioSampleIndex + (long)length <= audioEffect.StartPoint || frame.AudioSampleIndex > audioEffect.EndPoint) return false;
        }
        if (effect is not IContinuousEffect continuous || !continuous.IsScoped && frame.Clip is null) return true;
        long start = continuous.IsScoped ? continuous.StartPoint : frame.Clip?.StartFrame ?? 0;
        long end = continuous.IsScoped ? continuous.EndPoint : start + (frame.Clip?.GetEffectiveDuration() ?? 1);
        return end > start && frame.FrameIndex >= start && frame.FrameIndex < end;
    }

    private EffectExecutionContext FrameFor(IEffect effect)
    {
        float progress = frame.Progress;
        if (effect is IContinuousEffect continuous && frame.Clip is not null)
        {
            long start = continuous.IsScoped ? continuous.StartPoint : frame.Clip.StartFrame;
            long end = continuous.IsScoped ? continuous.EndPoint : start + frame.Clip.GetEffectiveDuration();
            progress = end > start ? Math.Clamp((float)((long)frame.FrameIndex - start) / (end - start), 0, 1) : 0;
        }
        return new()
        {
            Clip = frame.Clip, FrameIndex = frame.FrameIndex, AudioSampleIndex = frame.AudioSampleIndex,
            Progress = progress, ClipProgress = frame.ClipProgress, TargetWidth = frame.TargetWidth, TargetHeight = frame.TargetHeight,
            RelativeWidth = frame.RelativeWidth, RelativeHeight = frame.RelativeHeight, CancellationToken = frame.CancellationToken,
        };
    }

    private void ReleaseUnusedLoopPictures(FullDynamicSlotResult pending)
    {
        var retained = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        foreach (var slot in outputs.Values)
            CollectPayloadPictures(slot.Payload, retained);
        CollectPayloadPictures(pending.Payload, retained);
        if (sourcePicture is not null) retained.Add(sourcePicture);
        foreach (var picture in Pictures.Where(p => !retained.Contains(p)).ToArray())
        {
            Pictures.Remove(picture);
            picture.Dispose();
        }
    }

    public void Dispose() { }

    private sealed class NodeRuntimeServices(
        FullDynamicEffectExecution execution,
        FullDynamicEffectNode node,
        IReadOnlyDictionary<string, FullDynamicSlotResult> inputSlots,
        ClipPositionTuple position,
        bool preserveAspect) : IFullDynamicNodeRuntimeServices
    {
        public ClipPositionTuple Position { get; private set; } = position;
        public bool PreserveAspect { get; private set; } = preserveAspect;

        public IPicture TrackPicture(IPicture picture) => execution.Track(picture);

        public ClipPositionTuple GetInputPosition(string port) =>
            inputSlots.TryGetValue(port, out var slot) ? slot.Position : execution.initialPosition;

        public void UpdatePosition(ClipPositionTuple newPosition, bool newPreserveAspect)
        {
            Position = newPosition;
            PreserveAspect = newPreserveAspect;
        }

        public object ReadSourcePicture() => execution.ReadPicture();

        public IPicture ReadUnderPicture() =>
            execution.underPicture ?? throw new InvalidOperationException("Underlying picture unavailable.");

        public IAudioSamples<float> ReadSourceAudio() => execution.ReadAudio();

        public IAudioSamples<float> ReadUnderAudio() =>
            execution.underAudio ?? throw new InvalidOperationException("Underlying audio unavailable.");

        public object? ReadClipValueEndpoint(IClipValueEndpointProvider endpoint)
        {
            object? val = ClipValueFrameContext.Current?.Read(execution.frame.Clip!, execution.frame.FrameIndex, endpoint)
                ?? throw new ClipValueBindingException($"Endpoint {node.State.Id} is unavailable.");
            if (val is IPicture pic) return execution.Track(EffectPictureProcessing.Copy(pic));
            if (val is VectorPicture vec) return VectorPictureEffectProcessing.Copy(vec);
            return val;
        }

        public object? ComputeEffect(IEffect effect, EffectExecutionContext context)
        {
            var parameters = context.Parameters.ToDictionary(p => p.Key, p => p.Value is IPicture pic
                ? execution.Track(EffectPictureProcessing.Copy(pic))
                : p.Value is VectorPicture vec ? VectorPictureEffectProcessing.Copy(vec) : p.Value);
            object? input = parameters.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey);
            if (execution.processFromCanvas && effect.CanProcessFromCanvas && input is IPicture picture
                && Position.TargetWidth > 0 && Position.TargetHeight > 0
                && (picture.Width != Position.TargetWidth || picture.Height != Position.TargetHeight))
                input = execution.Track(EffectPictureProcessing.Resize(picture, Position.TargetWidth, Position.TargetHeight, PreserveAspect));

            var values = new Dictionary<string, object?>();
            foreach (var p in parameters)
            {
                values[node.FullValueKeys.TryGetValue(p.Key, out var fullKey) ? fullKey : $"full://{node.State.Id}/{p.Key}"] = p.Value;
                if (node.State.Bindings.TryGetValue(p.Key, out var binding)) values[binding] = p.Value;
            }

            using var valueScope = ValueProviderFrameContext.PushValues(values);
            IRenderContext.CurrentFrameBuffer = input as IPicture;
            object? computed;
            if (effect is IAudioMixture audioMixer)
            {
                var upper = parameters.GetValueOrDefault(AudioMixtureProviderBase.UpperInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Upper audio unavailable.");
                var lower = parameters.GetValueOrDefault(AudioMixtureProviderBase.LowerInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Lower audio unavailable.");
                computed = audioMixer.Mix(upper, lower);
            }
            else if (effect is IMixture mixture)
            {
                var upper = parameters.GetValueOrDefault(MixtureProviderBase.UpperInputKey) as IPicture
                    ?? throw new InvalidOperationException("Upper picture unavailable.");
                var lower = parameters.GetValueOrDefault(MixtureProviderBase.LowerInputKey) as IPicture
                    ?? throw new InvalidOperationException("Lower picture unavailable.");
                var up = parameters.GetValueOrDefault(MixtureProviderBase.ContentPositionKey) is ClipPositionTuple contentPosition
                    ? contentPosition : GetInputPosition(MixtureProviderBase.UpperInputKey);
                var lo = GetInputPosition(MixtureProviderBase.LowerInputKey);
                var pixelMode = execution.pixelMode ?? lower.BitPerPixel;
                if (mixture is ClassicOverlayMixture)
                {
                    computed = EffectPictureProcessing.Mix(mixture, null,
                        [new MixtureLayer(lower, lo), new MixtureLayer(upper, up)],
                        pixelMode, context.TargetWidth, context.TargetHeight);
                }
                else
                {
                    if (lo.TargetX != 0 || lo.TargetY != 0 || lower.Width != context.TargetWidth || lower.Height != context.TargetHeight
                        || lo.Rotation != 0 || lo.Opacity < 1f)
                    {
                        lower = execution.Track(EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, null,
                            [new MixtureLayer(lower, lo)], pixelMode, context.TargetWidth, context.TargetHeight));
                    }
                    computed = EffectPictureProcessing.Mix(mixture, lower, [new MixtureLayer(upper, up)],
                        pixelMode, context.TargetWidth, context.TargetHeight);
                }
                Position = new(0, 0, context.TargetWidth, context.TargetHeight, false);
            }
            else
            {
                computed = EffectPictureProcessing.Compute(effect, new EffectExecutionContext
                {
                    Input = input, Parameters = parameters, InputTypes = context.InputTypes, Clip = context.Clip,
                    FrameIndex = context.FrameIndex, AudioSampleIndex = context.AudioSampleIndex,
                    Progress = context.Progress, ClipProgress = context.ClipProgress, TargetWidth = context.TargetWidth,
                    TargetHeight = context.TargetHeight, RelativeWidth = context.RelativeWidth, RelativeHeight = context.RelativeHeight,
                    CancellationToken = context.CancellationToken,
                }, values);
            }

            if (computed is IReadOnlyDictionary<string, object?> dict)
                foreach (var item in dict.Values)
                    if (item is IPicture outputPicture) execution.Track(outputPicture);
            if (computed is IPicture rendered) execution.Track(rendered);
            if (computed is ClipPositionTuple pos && effect is IClipPositionProvider or IContinuousClipPositionProvider)
            {
                Position = Position.Apply(pos);
                PreserveAspect &= effect is IClipPositionProvider p ? p.PreserveAspectRatio : ((IContinuousClipPositionProvider)effect).PreserveAspectRatio;
            }
            return computed;
        }
    }
}
