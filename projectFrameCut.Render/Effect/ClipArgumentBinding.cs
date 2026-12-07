using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Collections.Concurrent;
using projectFrameCut.Shared;
using System.Runtime.CompilerServices;

namespace projectFrameCut.Render.Effect;

internal interface IClipParameterPipeline
{
    IEnumerable<IEffect> NodeEffects { get; }
    IReadOnlyDictionary<string, object?> EvaluateParameters(IClip clip, uint frame,
        IReadOnlyDictionary<string, string> bindings, bool initializing = false, IReadOnlyDictionary<string, object?>? initialized = null);
}

internal interface IClipParameterStagePlan
{
    IClipParameterPipeline? ParameterPipeline { get; }
}

public static class ClipArgumentBinding
{
    private sealed record FrameCopy(IClip Source, uint Frame, int Revision, IReadOnlyDictionary<string, object?>? Outputs = null,
        IReadOnlyDictionary<Guid, object>? Exports = null)
    {
        public bool ShouldRender { get; set; } = true;
    }

    private sealed class ParameterState
    {
        public int Revision { get; init; }
        public Dictionary<string, string> FrameBindings { get; } = new(StringComparer.Ordinal);
        public Guid[] Endpoints { get; init; } = [];
        public IReadOnlyDictionary<string, object?> InitializedValues { get; init; } = new Dictionary<string, object?>();
    }

    private sealed class ParameterStateCache
    {
        public readonly Lock Sync = new();
        public ParameterState? State { get; set; }
    }

    private static readonly ConditionalWeakTable<IClipParameterPipeline, ParameterStateCache> States = new();

    private static ParameterState GetState(IClip clip, IClipParameterPipeline pipeline)
    {
        var cache = States.GetValue(pipeline, _ => new ParameterStateCache());
        int revision = GetStateRevision(clip);
        lock (cache.Sync)
        {
            if (cache.State is null || cache.State.Revision != revision)
                cache.State = BuildState(clip, pipeline, revision);
            return cache.State;
        }
    }

    private static int GetStateRevision(IClip clip)
    {
        var hash = new HashCode();
        foreach (var provider in (clip.EffectProvidersInstances ?? []).OrderBy(p => p.Id))
        {
            hash.Add(provider.Id);
            hash.Add(provider.Enabled);
            hash.Add(provider.Stage);
            foreach (var binding in provider.AnchorsBindingState.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                hash.Add(binding.Key, StringComparer.Ordinal);
                hash.Add(binding.Value, StringComparer.Ordinal);
            }
        }
        foreach (var field in clip.ArgumentFields.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            hash.Add(field.Key, StringComparer.Ordinal);
            hash.Add(field.Value.Evaluation);
        }
        return hash.ToHashCode();
    }

    private static ParameterState BuildState(IClip clip, IClipParameterPipeline pipeline, int revision)
    {
        var providers = (clip.EffectProvidersInstances ?? []).ToDictionary(p => p.Id);
        var fields = clip.ArgumentFields;
        var arguments = providers.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
        var nonDeterministic = pipeline.NodeEffects.Where(e => !e.IsDeterministic).Select(e => e.BindedEffectProvidingSystemID).ToHashSet();
        bool IsConstant(string source) => DynamicEffectBindings.IsInitializationBinding(source, providers,
            id => !nonDeterministic.Contains(id.ToString()));

        var constant = new Dictionary<string, string>(StringComparer.Ordinal);
        var frame = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments is { Enabled: true })
            foreach (var (field, source) in arguments.EnumerateFieldBindings())
            {
                if (!fields.TryGetValue(field, out var descriptor) || source == IEffectProvider.NoConnectionGUID.ToString()) continue;
                bool initialize = descriptor.Evaluation != ClipArgumentEvaluation.PerFrame && IsConstant(source);
                if (!initialize && descriptor.Evaluation == ClipArgumentEvaluation.Initialization)
                    throw new InvalidOperationException($"Clip {clip.Id} parameter '{field}' requires an initialization-time value.");
                (initialize ? constant : frame)[source] = source;
            }
        foreach (var source in providers.Values.Where(p => p.Enabled && p.Stage != EffectStage.Parameters)
            .SelectMany(p => p.AnchorsBindingState).Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key)).Select(p => p.Value))
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _)
                && providers.GetValueOrDefault(id)?.Stage == EffectStage.Parameters && !constant.ContainsKey(source))
                (IsConstant(source) ? constant : frame)[source] = source;

        var state = new ParameterState
        {
            Revision = revision,
            Endpoints = providers.Values.OfType<IClipValueEndpointProvider>().Where(p => p.Stage == EffectStage.Parameters
                && p.IsExport && p.Enabled && p.GetMainInputSource() != IEffectProvider.NoConnectionGUID.ToString()).Select(p => p.Id).ToArray(),
            InitializedValues = constant.Count == 0 ? new Dictionary<string, object?>()
                : pipeline.EvaluateParameters(clip, clip.StartFrame, constant, initializing: true),
        };
        foreach (var pair in frame) state.FrameBindings.Add(pair.Key, pair.Value);
        return state;
    }

    public static IReadOnlyDictionary<string, object> GetInitializationArguments(IClip clip)
    {
        var fields = clip.ArgumentFields.Where(p => p.Value.Evaluation == ClipArgumentEvaluation.Initialization).ToArray();
        if (fields.Length == 0) return new Dictionary<string, object>();
        var values = fields.ToDictionary(p => p.Key, p => clip.ReadArgumentValue(p.Key));
        if (clip.EffectProvidersInstances?.OfType<ClipArgumentProvider>().SingleOrDefault() is not { Enabled: true } provider)
            return values;
        var pipeline = (clip.EffectStagePlan as IClipParameterStagePlan)?.ParameterPipeline;
        var initialized = pipeline is null ? null : GetState(clip, pipeline).InitializedValues;
        foreach (var (key, _) in fields)
            if (provider.TryGetFieldBinding(key, out var source) && initialized?.GetValueOrDefault(source) is { } value)
                values[key] = value;
            else if (provider.StaticValues.TryGetValue(key, out value))
                values[key] = value;
        return values;
    }

    internal static void Initialize(IClip clip)
    {
        if ((clip.EffectStagePlan as IClipParameterStagePlan)?.ParameterPipeline is { } pipeline)
            GetState(clip, pipeline);
    }

    internal static bool TryReadOutput(IClip? clip, uint frame, string source, out object? value)
    {
        value = null;
        if (clip is null) return false;
        if (!Copies.TryGetValue(clip, out var copy) && TryGetFrame(clip, frame, out var frameClip))
            Copies.TryGetValue(frameClip!, out copy);
        return copy?.Frame == frame && copy.Outputs?.TryGetValue(source, out value) == true;
    }
    private static readonly ConditionalWeakTable<IClip, FrameCopy> Copies = new();

    public static bool IsFrameCopy(IClip clip) => Copies.TryGetValue(clip, out _);

    internal static IClip GetOwner(IClip clip) => Copies.TryGetValue(clip, out var copy) ? copy.Source : clip;

    internal static uint GetFrameIndex(IClip clip, uint fallback) => Copies.TryGetValue(clip, out var copy) ? copy.Frame : fallback;

    public static bool ShouldRender(IClip frameClip) => Copies.TryGetValue(frameClip, out var copy) ? copy.ShouldRender
        : frameClip.EffectsInstances?.OfType<IRenderEffectPipeline>().FirstOrDefault(g => g.Stage == EffectStage.Render)
            ?.ShouldRender(frameClip, (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? frameClip.StartFrame)) ?? true;

    internal static bool TryGetFrame(IClip clip, uint frame, out IClip? result)
    {
        result = null;
        return ClipValueFrameContext.Current?.TryGetComputed((typeof(ClipArgumentBinding), clip.Id, frame), out result) == true;
    }

    internal static void RememberFrame(IClip clip, uint frame)
    {
        if (ClipValueFrameContext.Current is not { } context) return;
        var key = (typeof(ClipArgumentBinding), clip.Id, frame);
        context.SetComputed(key, clip);
        if (Copies.TryGetValue(clip, out var copy) && copy.Exports is { } exports)
            foreach (var (endpoint, value) in exports) context.Publish(clip, frame, endpoint, value, checkAvailability: false);
    }

    public static IClip InitializeFrame(IClip clip, uint frame) => InitializeFrame(clip, frame, readVisibility: true);

    internal static IClip InitializeFrame(IClip clip, uint frame, bool readVisibility)
    {
        if (Rendering.FrameHashContext.Current is { } context)
            return context.Evaluate((typeof(ClipArgumentBinding), clip.Id, frame), () => InitializeFrameCore(clip, frame, readVisibility), c => c, _ => { });
        return InitializeFrameCore(clip, frame, readVisibility);
    }

    private static IClip InitializeFrameCore(IClip clip, uint frame, bool readVisibility)
    {
        int revision = GetStateRevision(clip);
        if (Copies.TryGetValue(clip, out var copy))
        {
            if (copy.Frame == frame && copy.Revision == revision)
            {
                RememberFrame(clip, frame);
                return clip;
            }
            clip = copy.Source;
        }
        if (TryGetFrame(clip, frame, out var cached))
        {
            RememberFrame(cached!, frame);
            return cached!;
        }
        using var clipScope = ValueProviderFrameContext.PushClip(clip);
        try
        {
            var provider = clip.EffectProvidersInstances?.OfType<ClipArgumentProvider>().SingleOrDefault();
            var pipeline = (clip.EffectStagePlan as IClipParameterStagePlan)?.ParameterPipeline;
            if (provider is not { Enabled: true } && pipeline is null)
            {
                var graph = clip.EffectsInstances?.OfType<IRenderEffectPipeline>().FirstOrDefault(g => g.Stage == EffectStage.Render);
                if (graph is null) return clip;
                var frameClip = clip.CopyForFrame();
                bool visible = !readVisibility || graph.ShouldRender(clip, frame);
                Copies.Add(frameClip, new(clip, frame, revision) { ShouldRender = visible });
                RememberFrame(frameClip, frame);
                return frameClip;
            }
            using var context = ValueProviderFrameContext.PushFrame(frame, clip.GetEffectiveDuration() > 0
                ? Math.Clamp((float)((long)frame - clip.StartFrame) / clip.GetEffectiveDuration(), 0, 1) : 0);
            var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
            var exports = new Dictionary<Guid, object>();
            if (pipeline is not null)
            {
                var state = GetState(clip, pipeline);
                foreach (var pair in state.InitializedValues) outputs.Add(pair.Key, pair.Value);
                var initialized = state.InitializedValues.Where(p => !state.FrameBindings.ContainsKey(p.Key)).ToDictionary();
                var requested = state.FrameBindings;
                if (state.Endpoints.Length > 0)
                {
                    requested = new(requested);
                    foreach (var id in state.Endpoints) requested.TryAdd(id.ToString(), id.ToString());
                }
                foreach (var pair in pipeline.EvaluateParameters(clip, frame, requested, initialized: initialized))
                    outputs[pair.Key] = pair.Value;
                foreach (var id in state.Endpoints)
                    if (outputs.GetValueOrDefault(id.ToString()) is { } value) exports[id] = value;
            }
            var bindings = pipeline is null ? null : provider?.EnumerateFieldBindings().ToDictionary(p => p.Key, p => outputs.GetValueOrDefault(p.Value));
            var arguments = provider is { Enabled: true } ? provider.Evaluate(clip, bindings) : new Dictionary<string, object>();
            var fields = clip.ArgumentFields;
            foreach (var key in arguments.Keys.Where(key => fields[key].Evaluation == ClipArgumentEvaluation.Initialization).ToArray())
                arguments.Remove(key);
            var result = arguments.Count > 0 ? clip.HandleArguments(arguments) : clip.CopyForFrame();
            if (ReferenceEquals(result, clip) || result.Id != clip.Id)
                throw new InvalidOperationException("The clip argument handler must return a frame copy with the same id.");
            var frameCopy = new FrameCopy(clip, frame, revision, outputs, exports);
            Copies.Add(result, frameCopy);
            RememberFrame(result, frame);
            using var frameClipScope = ValueProviderFrameContext.PushClip(result);
            if (readVisibility)
                frameCopy.ShouldRender = result.EffectsInstances?.OfType<IRenderEffectPipeline>()
                    .FirstOrDefault(g => g.Stage == EffectStage.Render)?.ShouldRender(result, frame) ?? true;
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            ClipInitializationFailure.Mark(clip, "ClipArguments", ex);
            Logger.Log(ex, $"Initialize arguments for clip {clip.Id}, frame {frame}", nameof(ClipArgumentBinding));
            return clip;
        }
    }
}

public sealed class ClipArgumentFrameCache
{
    private readonly ConcurrentDictionary<(Guid Clip, uint Frame), Lazy<IClip>> clips = new();

    public IClip Get(IClip clip, uint frame, Action<IClip>? initialize = null)
    {
        if (Rendering.FrameHashContext.Current is { } context)
            return context.Evaluate((typeof(ClipArgumentFrameCache), clip.Id, frame), () =>
            {
                if (!ClipArgumentBinding.IsFrameCopy(clip)) initialize?.Invoke(clip);
                return ClipArgumentBinding.InitializeFrame(clip, frame);
            }, c => c, _ => { });
        var result = clips.GetOrAdd((clip.Id, frame), _ => new(() =>
        {
            if (ClipArgumentBinding.TryGetFrame(clip, frame, out var cached)) return cached!;
            if (!ClipArgumentBinding.IsFrameCopy(clip)) initialize?.Invoke(clip);
            return ClipArgumentBinding.InitializeFrame(clip, frame);
        })).Value;
        ClipArgumentBinding.RememberFrame(result, frame);
        return result;
    }

    public void RemoveFrame(uint frame)
    {
        foreach (var key in clips.Keys)
            if (key.Frame == frame) clips.TryRemove(key, out _);
    }

    public void Clear() => clips.Clear();
}
