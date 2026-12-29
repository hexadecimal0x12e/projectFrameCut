using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

internal enum FullDynamicInputSourceKind
{
    Static,
    UpstreamNode,
    InputAnchor,
    ClipPosition,
    ClipAudio,
    BuiltIn,
    ClipArgument,
    ContentSource,
    MissingSource,
}

internal readonly record struct FullDynamicInputBinding(
    string Key,
    EffectArgumentFieldType FieldType,
    FullDynamicInputSourceKind Kind,
    int UpstreamNodeIndex = -1,
    string? UpstreamOutputKey = null,
    string? RawBinding = null,
    object? StaticValue = null);

internal sealed record FullDynamicEffectNode(
    int NodeIndex,
    IEffectProvider Provider,
    EffectProviderTypeState State,
    IEffect[] Effects,
    IFullDynamicValueProviderEffect Computation,
    IReadOnlyDictionary<string, EffectArgumentFieldType> InputTypes,
    IReadOnlyDictionary<string, EffectArgumentFieldType> OutputTypes,
    IReadOnlyDictionary<string, EffectPortTypeContract?> OutputContracts,
    Dictionary<string, string> FullValueKeys,
    FullDynamicInputBinding[] InputBindings,
    FullDynamicFeedback? Feedback,
    bool HasSideEffects);

internal abstract record FullDynamicExecutionStep;

internal sealed record FullDynamicNodeStep(FullDynamicEffectNode Node) : FullDynamicExecutionStep;

internal sealed record FullDynamicLoopStep(
    FullDynamicEffectNode LoopNode,
    FullDynamicFeedback Feedback,
    FullDynamicExecutionStep[] ConditionSteps,
    FullDynamicExecutionStep[] BodySteps) : FullDynamicExecutionStep;

internal static class FullDynamicEffectPipelineBuilder
{
    public static Dictionary<string, IEffect> Build(IReadOnlyDictionary<Guid, IEffectProvider> providers,
        Dictionary<string, IEffect>? previous, IClip? clip, object? inputDataFormat)
    {
        var result = new Dictionary<string, IEffect>();
        var owned = new List<IDisposable>();
        try
        {
            Rendering.TransformProcessing.ValidateProviders(providers);
            foreach (var provider in providers.Values) provider.ValidateOutputFields();
            var types = new EffectFieldTypeResolution(providers, inputDataFormat: inputDataFormat);
            var errors = types.Diagnostics.Where(d => d.Code != "BindingCycle").ToArray();
            if (errors.Length > 0) throw new InvalidOperationException(string.Join(" ", errors.Select(e => e.Message)));
            var speedProviders = providers.Where(p => p.Value.Stage == EffectStage.SpeedVariance).ToDictionary();
            if (speedProviders.Count > 0
                && DynamicEffectBindings.Validate(speedProviders, types, forward: true) is { Count: > 0 } speedErrors)
                throw new InvalidOperationException(string.Join(" ", speedErrors.Select(e => e.Message)));
            var pipelines = new Dictionary<EffectStage, FullDynamicEffectPipeline>();
            var rawNodes = new Dictionary<Guid, (IEffectProvider Provider, EffectProviderTypeState State, IEffect[] Effects, IFullDynamicValueProviderEffect Computation, FullDynamicFeedback? Feedback, bool HasSideEffects)>();
            int index = 0;
            foreach (var provider in providers.Values.OrderBy(p => p.Id))
            {
                if (provider is RenderOutputProvider or AudioOutputProvider or ClipArgumentProvider) continue;
                var state = EffectProviderTypeState.Capture(provider);
                bool scheduled = provider.Stage == EffectStage.SpeedVariance || (provider.TypeOfEffect != EffectType.SpeedVarianceProvider
                    && (provider.Target.HasFlag(EffectTarget.ValueProvider)
                    || provider.Stage is EffectStage.Render or EffectStage.VectorContent or EffectStage.Composition
                        && provider.TypeOfEffect != EffectType.Transform));
                var parameters = state.Parameters.ToDictionary(p => p.Key, p => p.Value!);
                foreach (var pair in state.Metadata.Where(p => p.Key == IEffectProvider.IsContinuousEffectParameterKey)) parameters[pair.Key] = pair.Value;
                foreach (var field in state.Bindings.Where(p => state.Fields.ContainsKey(p.Key)
                    && p.Value != IEffectProvider.NoConnectionGUID.ToString()))
                    parameters[field.Key] = scheduled
                        ? (Func<object>)(() => ValueProviderFrameContext.Get($"full://{state.Id}/{field.Key}")!)
                        : (Func<object>)(() => FullDynamicEffectStagePlan.Read(pipelines, provider.Stage, field.Value)!);
                IEffect[] effects;
                if (provider is IClipValueEndpointProvider || provider is Compose.MixtureSourceProvider or Compose.AudioMixtureSourceProvider) effects = [];
                else if (scheduled && provider.SupportsImplementTypes.Contains(EffectImplementType.FullDynamicValueProvider))
                    effects = provider.Build(EffectImplementType.FullDynamicValueProvider, parameters);
                else
                {
                    var implementation = ReadImplementation(provider);
                    effects = provider.Build(implementation, parameters, types.GetBuildDataFormat(provider));
                }
                foreach (var effect in effects)
                {
                    if (effect is IDisposable disposable) owned.Add(disposable);
                    effect.Index = index++;
                    effect.Enabled = provider.Enabled;
                    effect.BindedEffectProvidingSystemID = provider.Id.ToString();
                }
                if (scheduled)
                {
                    IFullDynamicValueProviderEffect computation = WrapUniformComputation(provider, effects);
                    FullDynamicFeedback? feedback = null;
                    bool hasSideEffects = false;
                    if (computation is IFullDynamicSchedulingEffect sched)
                    {
                        feedback = sched.Feedback;
                        hasSideEffects = sched.HasSideEffects;
                    }
                    else if (computation is FullDynamicChainEffect chain)
                    {
                        foreach (var stage in chain.Stages.OfType<IFullDynamicSchedulingEffect>())
                        {
                            feedback ??= stage.Feedback;
                            if (stage.HasSideEffects) hasSideEffects = true;
                        }
                    }
                    rawNodes.Add(provider.Id, (provider, state, effects, computation, feedback, hasSideEffects));
                }
                else
                    for (int i = 0; i < effects.Length; i++) result[$"{provider.Id}_{i}"] = effects[i];
            }
            ValidateConnections(providers, rawNodes);

            foreach (var stage in rawNodes.Values.Select(n => n.Provider.Stage)
                .Concat(providers.Values.Where(p => p is RenderOutputProvider or AudioOutputProvider or ClipArgumentProvider).Select(p => p.Stage)).Distinct())
            {
                if (providers.Values.Count(p => p.Stage == stage && p.IsFinalOutputSource()) > 1)
                    throw new InvalidOperationException($"Multiple final outputs in {stage}.");
                var stageRawNodes = rawNodes.Where(p => p.Value.Provider.Stage == stage).ToDictionary();
                var contentSources = providers.Values
                    .Where(p => p.Stage is EffectStage.Text or EffectStage.VectorContent && !rawNodes.ContainsKey(p.Id))
                    .Select(p => p.Id).ToHashSet();
                var (stageNodes, steps, fanOut) = CompileStagePlan(stageRawNodes, types, contentSources, stage, clip);
                var pipeline = new FullDynamicEffectPipeline(providers, stageNodes, steps, fanOut, types, stage, contentSources);
                owned.Add(pipeline);
                if (stage == EffectStage.SpeedVariance)
                {
                    var speed = SpeedVarianceStage.Create(speedProviders.Values, pipeline.NodeEffects, types, pipeline, pipeline.EvaluateSpeed);
                    if (speed is IDisposable disposable) owned.Add(disposable);
                    if (speed is not null) result[SpeedVarianceStage.EffectKey] = speed;
                    continue;
                }
                pipelines[stage] = pipeline;
                if (stage == EffectStage.Parameters && clip is not null) continue;
                if (!DynamicEffectCalculation.Supports(stage)) continue;
                IEffect host = stage switch
                {
                    EffectStage.VectorContent => new FullDynamicVectorPipeline(pipeline),
                    EffectStage.Composition => new FullDynamicMixturePipeline(pipeline),
                    _ => pipeline,
                };
                result[host.TypeName] = host;
            }
            if (previous is not null)
                foreach (var pair in previous.Where(p => string.IsNullOrWhiteSpace(p.Value.BindedEffectProvidingSystemID)
                    && !(speedProviders.Count > 0 && p.Value is ISpeedVarianceProvider))) result.TryAdd(pair.Key, pair.Value);
            if (clip is not null)
            {
                var plan = new FullDynamicEffectStagePlan(clip, pipelines);
                clip.EffectStagePlan?.Dispose();
                clip.EffectStagePlan = plan;
            }
            foreach (var old in previous?.Values.OfType<IDisposable>().Distinct() ?? [])
                if (!result.Values.Any(e => ReferenceEquals(e, old))) old.Dispose();
            return result;
        }
        catch
        {
            var pipelines = owned.OfType<FullDynamicEffectPipeline>().ToArray();
            foreach (var disposable in owned.Distinct())
                if (disposable is FullDynamicEffectPipeline || !pipelines.Any(p => p.NodeEffects.Any(e => ReferenceEquals(e, disposable)))) disposable.Dispose();
            throw;
        }
    }

    private static IFullDynamicValueProviderEffect WrapUniformComputation(IEffectProvider provider, IEffect[] effects)
    {
        if (effects.Length == 0)
            return new FullDynamicSourceNodeEffect(provider);
        if (provider.Stage == EffectStage.SpeedVariance && effects is [ISpeedVarianceProvider speed])
            return new FullDynamicSpeedVarianceEffect(speed);
        if (effects.Length == 1)
            return effects[0] as IFullDynamicValueProviderEffect ?? new FullDynamicValueEffect(effects[0]);
        var wrapped = effects.Select(e => e as IFullDynamicValueProviderEffect ?? new FullDynamicValueEffect(e)).ToArray();
        return new FullDynamicChainEffect(wrapped, effects);
    }

    private static (Dictionary<Guid, FullDynamicEffectNode> Nodes, FullDynamicExecutionStep[] Steps, Dictionary<(int, string), int> FanOut) CompileStagePlan(
        Dictionary<Guid, (IEffectProvider Provider, EffectProviderTypeState State, IEffect[] Effects, IFullDynamicValueProviderEffect Computation, FullDynamicFeedback? Feedback, bool HasSideEffects)> stageRawNodes,
        EffectFieldTypeResolution types,
        HashSet<Guid> contentSources,
        EffectStage stage,
        IClip? clip)
    {
        bool hideVideoSource = stage == EffectStage.Render && EmptySourceMigration.IsEmptyVideoSource(clip);
        bool hideAudioSource = stage == EffectStage.Render && EmptySourceMigration.IsEmptyAudioSource(clip);
        // Assign dense integer indices to every node in this stage.
        var orderedIds = stageRawNodes.Keys.OrderBy(id => id).ToArray();
        var indexById = new Dictionary<Guid, int>(orderedIds.Length);
        for (int i = 0; i < orderedIds.Length; i++) indexById[orderedIds[i]] = i;

        var fanOut = new Dictionary<(int, string), int>();
        var nodes = new Dictionary<Guid, FullDynamicEffectNode>(orderedIds.Length);
        foreach (var id in orderedIds)
        {
            var raw = stageRawNodes[id];
            int nodeIdx = indexById[id];
            var inputTypes = new Dictionary<string, EffectArgumentFieldType>(raw.State.Fields.Count, StringComparer.Ordinal);
            foreach (var key in raw.State.Fields.Keys) inputTypes[key] = types.GetInputType(raw.Provider, key);
            var outputTypes = new Dictionary<string, EffectArgumentFieldType>(raw.State.Outputs.Count, StringComparer.Ordinal);
            var outputContracts = new Dictionary<string, EffectPortTypeContract?>(raw.State.Outputs.Count, StringComparer.Ordinal);
            foreach (var key in raw.State.Outputs.Keys)
            {
                outputTypes[key] = types.GetOutputType(raw.Provider, key);
                outputContracts[key] = types.GetOutputContract(raw.Provider, key);
            }
            var fullKeys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in raw.State.Fields.Keys) fullKeys[key] = $"full://{raw.State.Id}/{key}";
            foreach (var key in raw.State.Outputs.Keys) fullKeys.TryAdd(key, $"full://{raw.State.Id}/{key}");

            var inputBindings = new List<FullDynamicInputBinding>(raw.State.Fields.Count);
            foreach (var (fieldKey, descriptor) in raw.State.Fields)
            {
                var fieldType = inputTypes[fieldKey];
                var binding = raw.State.Bindings.GetValueOrDefault(fieldKey);
                if (string.IsNullOrWhiteSpace(binding) || binding == IEffectProvider.NoConnectionGUID.ToString())
                {
                    var staticVal = raw.State.Parameters.GetValueOrDefault(fieldKey);
                    if (staticVal is string { Length: 0 } && (descriptor.FieldType.HasFlag(EffectArgumentFieldType.Any) || descriptor.FieldType.IsContent()))
                        staticVal = null;
                    inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.Static, StaticValue: staticVal));
                }
                else if (binding == IEffectProvider.InputAnchorGUID.ToString())
                    inputBindings.Add(hideVideoSource
                        ? new(fieldKey, fieldType, FullDynamicInputSourceKind.Static, StaticValue: null)
                        : new(fieldKey, fieldType, FullDynamicInputSourceKind.InputAnchor, RawBinding: binding));
                else if (binding == ValueProviderFrameContext.ClipPositionProviderId)
                    inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.ClipPosition, RawBinding: binding));
                else if (binding == ValueProviderFrameContext.ClipAudioProviderId)
                    inputBindings.Add(hideAudioSource
                        ? new(fieldKey, fieldType, FullDynamicInputSourceKind.Static, StaticValue: null)
                        : new(fieldKey, fieldType, FullDynamicInputSourceKind.ClipAudio, RawBinding: binding));
                else if (ValueProviderFrameContext.IsBuiltInSource(binding))
                    inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.BuiltIn, RawBinding: binding));
                else if (EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var srcId, out var srcPort))
                {
                    if (indexById.TryGetValue(srcId, out var srcIdx))
                    {
                        var srcState = stageRawNodes[srcId].State;
                        string resolvedPort = srcPort ?? (srcState.Outputs.Count == 1 ? srcState.Outputs.Keys.First() : EffectProviderAnchorExtensions.OutputKey);
                        inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.UpstreamNode, srcIdx, resolvedPort, binding));
                        var slotKey = (srcIdx, resolvedPort);
                        fanOut[slotKey] = fanOut.GetValueOrDefault(slotKey) + 1;
                    }
                    else if (contentSources.Contains(srcId))
                        inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.ContentSource, RawBinding: binding));
                    else
                        inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.ClipArgument, RawBinding: binding));
                }
                else
                    inputBindings.Add(new(fieldKey, fieldType, FullDynamicInputSourceKind.MissingSource, RawBinding: binding));
            }

            nodes[id] = new FullDynamicEffectNode(
                nodeIdx, raw.Provider, raw.State, raw.Effects, raw.Computation,
                inputTypes, outputTypes, outputContracts, fullKeys,
                [.. inputBindings], raw.Feedback, raw.HasSideEffects);
        }

        // Extract feedback loop bodies so the outer graph is a pure DAG.
        var nodeByIndex = nodes.Values.ToDictionary(n => n.NodeIndex);
        var loopBodies = new Dictionary<int, HashSet<int>>();
        var ownedByLoop = new HashSet<int>();
        foreach (var loop in nodes.Values.Where(n => n.Feedback is not null))
        {
            var body = FindLoopBody(loop, nodeByIndex);
            loopBodies[loop.NodeIndex] = body;
            ownedByLoop.UnionWith(body);
        }

        // Topologically sort outer nodes (excluding nodes owned by loop bodies).
        var outerIndices = nodes.Values.Select(n => n.NodeIndex).Where(idx => !ownedByLoop.Contains(idx)).ToHashSet();
        var sortedOuter = TopologicalSort(outerIndices, nodeByIndex, loopBodies, isLoopBody: false, loopHeadIndex: -1);

        var steps = new List<FullDynamicExecutionStep>(sortedOuter.Count);
        foreach (var idx in sortedOuter)
        {
            var node = nodeByIndex[idx];
            if (node.Feedback is { } fb && loopBodies.TryGetValue(idx, out var bodySet))
            {
                var sortedBody = TopologicalSort(bodySet, nodeByIndex, loopBodies, isLoopBody: true, loopHeadIndex: idx);
                var bodySteps = sortedBody.Select(bIdx => (FullDynamicExecutionStep)new FullDynamicNodeStep(nodeByIndex[bIdx])).ToArray();
                var condSet = FindLoopConditionDependencies(node, bodySet, nodeByIndex);
                var sortedCond = condSet.Count > 0
                    ? TopologicalSort(condSet, nodeByIndex, loopBodies, isLoopBody: true, loopHeadIndex: idx)
                    : [];
                var condSteps = sortedCond.Select(cIdx => (FullDynamicExecutionStep)new FullDynamicNodeStep(nodeByIndex[cIdx])).ToArray();
                steps.Add(new FullDynamicLoopStep(node, fb, condSteps, bodySteps));
            }
            else
            {
                steps.Add(new FullDynamicNodeStep(node));
            }
        }

        return (nodes, [.. steps], fanOut);
    }

    private static HashSet<int> FindLoopConditionDependencies(
        FullDynamicEffectNode loop,
        HashSet<int> bodySet,
        Dictionary<int, FullDynamicEffectNode> nodeByIndex)
    {
        var feedback = loop.Feedback!;
        var writtenVars = bodySet
            .Select(i => nodeByIndex[i].Provider)
            .OfType<EffectVariableWriteProvider>()
            .Select(w => w.VariableId)
            .ToHashSet();

        var condBinding = loop.InputBindings.FirstOrDefault(b => b.Key == feedback.ConditionInput);
        if (condBinding.Kind != FullDynamicInputSourceKind.UpstreamNode) return [];

        // Collect all ancestors of the condition input (excluding the loop head itself).
        var ancestors = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(condBinding.UpstreamNodeIndex);
        while (queue.TryDequeue(out var cur))
        {
            if (cur == loop.NodeIndex || !ancestors.Add(cur)) continue;
            foreach (var b in nodeByIndex[cur].InputBindings)
                if (b.Kind == FullDynamicInputSourceKind.UpstreamNode) queue.Enqueue(b.UpstreamNodeIndex);
        }

        // Seed nodes that change per iteration: body nodes, or variable reads of variables written in the body.
        var dynamicRoots = new HashSet<int>();
        foreach (var idx in ancestors)
        {
            if (bodySet.Contains(idx)
                || nodeByIndex[idx].Provider is EffectVariableReadProvider r && writtenVars.Contains(r.VariableId))
                dynamicRoots.Add(idx);
        }
        if (dynamicRoots.Count == 0) return [];

        // Include every ancestor reachable from any dynamicRoot (up to condBinding.UpstreamNodeIndex).
        var result = new HashSet<int>(dynamicRoots);
        bool added = true;
        while (added)
        {
            added = false;
            foreach (var idx in ancestors)
            {
                if (result.Contains(idx)) continue;
                if (nodeByIndex[idx].InputBindings.Any(b => b.Kind == FullDynamicInputSourceKind.UpstreamNode && result.Contains(b.UpstreamNodeIndex)))
                {
                    result.Add(idx);
                    added = true;
                }
            }
        }
        return result;
    }

    private static HashSet<int> FindLoopBody(FullDynamicEffectNode loop, Dictionary<int, FullDynamicEffectNode> nodeByIndex)
    {
        var feedback = loop.Feedback!;
        var body = new HashSet<int>();
        var queue = new Queue<(int NodeIdx, string? Port)>();
        queue.Enqueue((loop.NodeIndex, feedback.BodyOutput));
        while (queue.TryDequeue(out var src))
        {
            foreach (var candidate in nodeByIndex.Values)
            {
                if (candidate.NodeIndex == loop.NodeIndex || body.Contains(candidate.NodeIndex)) continue;
                bool matches = false;
                foreach (var binding in candidate.InputBindings)
                {
                    if (binding.Kind != FullDynamicInputSourceKind.UpstreamNode) continue;
                    if (binding.UpstreamNodeIndex == src.NodeIdx && (src.Port is null || binding.UpstreamOutputKey == src.Port))
                    {
                        matches = true;
                        break;
                    }
                }
                if (!matches) continue;
                body.Add(candidate.NodeIndex);
                queue.Enqueue((candidate.NodeIndex, null));
            }
        }
        return body;
    }

    private static List<int> TopologicalSort(
        HashSet<int> subset,
        Dictionary<int, FullDynamicEffectNode> nodeByIndex,
        Dictionary<int, HashSet<int>> loopBodies,
        bool isLoopBody,
        int loopHeadIndex)
    {
        var adj = subset.ToDictionary(i => i, _ => new HashSet<int>());
        var inDegree = subset.ToDictionary(i => i, _ => 0);

        void AddEdge(int from, int to)
        {
            if (from == to || !subset.Contains(from) || !subset.Contains(to)) return;
            if (adj[from].Add(to)) inDegree[to]++;
        }

        foreach (var idx in subset)
        {
            var node = nodeByIndex[idx];
            // Data dependencies of this node
            foreach (var binding in node.InputBindings)
            {
                if (binding.Kind != FullDynamicInputSourceKind.UpstreamNode) continue;
                if (node.Feedback?.FeedbackInput == binding.Key) continue;
                if (isLoopBody && binding.UpstreamNodeIndex == loopHeadIndex) continue;
                AddEdge(binding.UpstreamNodeIndex, idx);
            }
            // For an outer loop node, any external dependencies of its body nodes must also run before the loop.
            if (!isLoopBody && loopBodies.TryGetValue(idx, out var body))
            {
                foreach (var bIdx in body)
                    foreach (var binding in nodeByIndex[bIdx].InputBindings)
                        if (binding.Kind == FullDynamicInputSourceKind.UpstreamNode && subset.Contains(binding.UpstreamNodeIndex))
                            AddEdge(binding.UpstreamNodeIndex, idx);
            }
        }

        // Order side-effect variable writes before unrelated reads of the same VariableId when acyclic.
        var writesByVar = new Dictionary<Guid, List<int>>();
        var readsByVar = new Dictionary<Guid, List<int>>();
        foreach (var idx in subset)
        {
            var node = nodeByIndex[idx];
            if (node.Provider is EffectVariableWriteProvider w)
            {
                if (!writesByVar.TryGetValue(w.VariableId, out var list)) writesByVar[w.VariableId] = list = [];
                list.Add(idx);
            }
            else if (node.Provider is EffectVariableReadProvider r)
            {
                if (!readsByVar.TryGetValue(r.VariableId, out var list)) readsByVar[r.VariableId] = list = [];
                list.Add(idx);
            }
        }
        foreach (var (varId, writes) in writesByVar)
        {
            if (!readsByVar.TryGetValue(varId, out var reads)) continue;
            foreach (var w in writes)
                foreach (var r in reads)
                    if (!CanReach(r, w, adj)) AddEdge(w, r);
        }

        var ready = new PriorityQueue<int, int>();
        foreach (var (idx, deg) in inDegree)
            if (deg == 0) ready.Enqueue(idx, idx);

        var sorted = new List<int>(subset.Count);
        while (ready.Count > 0)
        {
            int cur = ready.Dequeue();
            sorted.Add(cur);
            foreach (var next in adj[cur])
                if (--inDegree[next] == 0) ready.Enqueue(next, next);
        }

        if (sorted.Count < subset.Count)
        {
            foreach (var idx in subset.OrderBy(i => i))
                if (!sorted.Contains(idx)) sorted.Add(idx);
        }
        return sorted;
    }

    private static bool CanReach(int start, int target, Dictionary<int, HashSet<int>> adj)
    {
        var visited = new HashSet<int>();
        var stack = new Stack<int>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            int cur = stack.Pop();
            if (cur == target) return true;
            if (!visited.Add(cur)) continue;
            if (adj.TryGetValue(cur, out var nexts))
                foreach (var n in nexts) stack.Push(n);
        }
        return false;
    }

    private static EffectImplementType ReadImplementation(IEffectProvider provider) =>
        Enum.TryParse<EffectImplementType>(provider.MetaData.GetValueOrDefault(EffectProviderBase.ImplementTypeParameterKey)?.ToString(), out var type)
            && type != EffectImplementType.NotSpecified ? type
            : EffectHelper.GetPicturePreference(provider.TypeName) ?? provider.DefaultImplementType;

    private static void ValidateConnections(
        IReadOnlyDictionary<Guid, IEffectProvider> providers,
        Dictionary<Guid, (IEffectProvider Provider, EffectProviderTypeState State, IEffect[] Effects, IFullDynamicValueProviderEffect Computation, FullDynamicFeedback? Feedback, bool HasSideEffects)> nodes)
    {
        var complete = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        void Visit(Guid id)
        {
            if (complete.Contains(id)) return;
            if (!visiting.Add(id)) throw new InvalidOperationException($"Unscoped full dynamic cycle at {id}.");
            var node = nodes[id];
            foreach (var (field, binding) in node.State.Bindings.Where(p => node.State.Fields.ContainsKey(p.Key)))
            {
                if (binding == IEffectProvider.NoConnectionGUID.ToString() || binding == IEffectProvider.InputAnchorGUID.ToString()
                    || ValueProviderFrameContext.IsBuiltInSource(binding)) continue;
                if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var upstream, out var port)
                    || !providers.TryGetValue(upstream, out var provider) || !provider.TryGetOutputField(port, out var output))
                    throw new InvalidOperationException($"Invalid source {binding} on {id}/{field}.");
                if (!nodes.ContainsKey(upstream)) continue;
                if (node.Feedback?.FeedbackInput == field || nodes[upstream].Feedback?.BodyOutput == output.Id) continue;
                Visit(upstream);
            }
            visiting.Remove(id);
            complete.Add(id);
        }
        foreach (var id in nodes.Keys) Visit(id);
    }
}
