using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Effect;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.Rendering;

/// <summary>Owns dependency snapshots for one frame operation, including its parallel clip jobs.</summary>
public sealed class FrameHashContext : IDisposable
{
    private static readonly AsyncLocal<FrameHashContext?> current = new();
    private readonly object gate = new();
    private readonly HwAccelPictureScope gpuScope;
    private readonly Dictionary<object, (object? Value, Action Release)> values = new();
    private readonly Dictionary<object, int> evaluating = new();
    private readonly Dictionary<int, int> waiting = new();
    private bool disposed;
    public static FrameHashContext? Current => current.Value;
    public FrameHashOptions Options { get; }
    public IReadOnlyList<RenderAPIBase.ClipAndTrack.IClip>? Clips { get; init; }
    public CancellationToken Token { get; }
    internal RenderFrameDiagnostics? Diagnostics { get; set; }
    private readonly FrameHashCache? cache;

    public FrameHashContext(FrameHashOptions options, CancellationToken token = default, FrameHashCache? cache = null)
        : this(options, token, cache, null) { }

    public FrameHashContext(FrameHashOptions options, CancellationToken token, FrameHashCache? cache, HwAccelPictureSession? gpuSession)
    {
        Options = options;
        Token = token;
        this.cache = cache;
        gpuScope = new(gpuSession);
    }

    public IDisposable Enter()
    {
        var previous = current.Value;
        current.Value = this;
        return new Scope(previous, gpuScope.Enter());
    }

    private sealed class Scope(FrameHashContext? previous, IDisposable gpuEntry) : IDisposable
    {
        public void Dispose() { gpuEntry.Dispose(); current.Value = previous; }
    }

    public T Evaluate<T>(object key, Func<T> compute, Func<T, T> copy, Action<T> release)
    {
        int thread = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            while (true)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                Token.ThrowIfCancellationRequested();
                if (values.TryGetValue(key, out var saved)) return copy((T)saved.Value!);
                if (!evaluating.TryGetValue(key, out int owner)) break;
                int dependency = owner;
                while (true)
                {
                    if (dependency == thread) throw new InvalidOperationException($"Frame dependency cycle at {key}.");
                    if (!waiting.TryGetValue(dependency, out int next)) break;
                    dependency = next;
                }
                waiting[thread] = owner;
                try { Monitor.Wait(gate, 50); }
                finally { waiting.Remove(thread); }
            }
            evaluating.Add(key, thread);
        }
        try
        {
            var value = compute();
            T snapshot;
            try { Token.ThrowIfCancellationRequested(); snapshot = copy(value); }
            catch { release(value); throw; }
            try
            {
                lock (gate) values.Add(key, (snapshot, () => release(snapshot)));
            }
            catch
            {
                release(snapshot);
                release(value);
                throw;
            }
            return value;
        }
        finally
        {
            lock (gate)
            {
                evaluating.Remove(key);
                Monitor.PulseAll(gate);
            }
        }
    }

    public IPicture? ReadPicture(object key, Func<IPicture?> compute) => Evaluate((key, PreviewSourceFrameContext.ReadingRaw), compute,
        p => p is null ? null : DynamicEffectGraph.CopyPicture(p), p => p?.Dispose());

    internal static T Compute<T>(IEffect effect, RenderAPIBase.ClipAndTrack.IClip clip, uint frame,
        object? input, int width, int height, int relativeWidth, int relativeHeight, Func<T> compute, float? progress = null)
    {
        if (Current is not { } hashes) return compute();
        var context = new EffectExecutionContext
        {
            Clip = clip, FrameIndex = frame, Input = input, TargetWidth = width, TargetHeight = height,
            RelativeWidth = relativeWidth, RelativeHeight = relativeHeight,
            Progress = progress ?? Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f),
            ClipProgress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f),
            Parameters = effect.Parameters.Where(p => !FrameHashHelper.IsRuntimeValue(p.Value)).ToDictionary(p => p.Key, p => (object?)p.Value),
            CancellationToken = hashes.Token,
        };
        return (T)hashes.ComputeEffect(effect, context, () => compute(),
            provider: FindBoundProvider(clip, effect.BindedEffectProvidingSystemID),
            effectIndex: effect.Index)!;
    }

    private static IEffectProvider? FindBoundProvider(RenderAPIBase.ClipAndTrack.IClip clip, string? systemId)
    {
        if (string.IsNullOrEmpty(systemId) || clip.EffectProvidersInstances is not { Length: > 0 } providers) return null;
        if (!Guid.TryParse(systemId, out var id)) return providers.FirstOrDefault(p => p.Id.ToString() == systemId);
        foreach (var provider in providers)
            if (provider.Id == id) return provider;
        return null;
    }

    internal object? ComputeEffect(IEffect effect, EffectExecutionContext context, Func<object?> compute,
        bool deterministic = true, IEffectProvider? provider = null, int effectIndex = 0)
    {
        // Picture/audio content can neither be hashed cheaply nor reused as a stable identity, so runtime
        // content effects bypass hashing and the shared node cache entirely.
        if (effect is IHwAccelPictureEffect || HasRuntimeContent(context)) return compute();
        deterministic &= effect.IsDeterministic && (provider?.IsDeterministic ?? true);
        object? Run()
        {
            var result = compute();
            if (Token.IsCancellationRequested)
            {
                if (!ReferenceEquals(result, context.Input)) ReleaseValue(result);
                Token.ThrowIfCancellationRequested();
            }
            return result;
        }
        if (deterministic && effect.IsFrameIndependent && provider is { IsFrameIndependent: true })
        {
            var identity = FrameHashHelper.GetEffectHash(effect, context, provider, effectIndex, Options, Token);
            if (identity.CanReuse && cache?.TryRead(identity.Hash, out var saved) == true) return saved;
            var result = Run();
            if (identity.CanReuse) cache?.Write(identity.Hash, result);
            return result;
        }
        // Frame-dependent results never hit the persistent cache; keep only per-frame memoization.
        return Evaluate((effect, context.Input, context.Clip?.Id, context.FrameIndex, context.Progress, context.TargetWidth,
            context.TargetHeight, context.RelativeWidth, context.RelativeHeight, ClipValueFrameContext.Current?.IsTransformInput),
            Run, CopyValue, ReleaseValue);
    }

    private static bool HasRuntimeContent(EffectExecutionContext context)
    {
        if (context.Input is IPicture or VectorPicture or projectFrameCut.Shared.IAudioSamples<float>) return true;
        foreach (var value in context.Parameters.Values)
            if (value is IPicture or VectorPicture or projectFrameCut.Shared.IAudioSamples<float>) return true;
        return false;
    }

    internal object? ReadEndpoint(Guid clip, Guid endpoint)
    {
        lock (gate) return values.GetValueOrDefault(("endpoint", clip, endpoint)).Value;
    }

    internal void PublishEndpoint(Guid clip, Guid endpoint, object value)
    {
        lock (gate)
        {
            var key = ("endpoint", clip, endpoint);
            if (values.ContainsKey(key)) return;
            var snapshot = CopyValue(value);
            values[key] = (snapshot, () => ReleaseValue(snapshot));
        }
    }

    internal static object? CopyValue(object? value) => value switch
    {
        IPicture p => DynamicEffectGraph.CopyPicture(p),
        VectorPicture v => VectorPictureEffectProcessing.Copy(v),
        projectFrameCut.Shared.IAudioSamples<float> audio => EffectFieldTypes.CopyAudio(audio),
        Array a => a.Clone(),
        IReadOnlyDictionary<string, object?> outputs => outputs.ToDictionary(p => p.Key, p => CopyValue(p.Value)),
        _ => value,
    };

    internal static void ReleaseValue(object? value)
    {
        if (value is IPicture picture) picture.Dispose();
        else if (value is IReadOnlyDictionary<string, object?> outputs)
            foreach (var item in outputs.Values.Distinct(ReferenceEqualityComparer.Instance)) ReleaseValue(item);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (evaluating.ContainsValue(Environment.CurrentManagedThreadId))
                throw new InvalidOperationException("Cannot dispose a frame context while evaluating one of its dependencies.");
            disposed = true;
            Monitor.PulseAll(gate);
            while (evaluating.Count > 0) Monitor.Wait(gate);
            foreach (var entry in values.Values)
            {
                try { entry.Release(); }
                catch (Exception ex) { Logger.Log(ex, "Release frame dependency", nameof(FrameHashContext)); }
            }
            values.Clear();
            gpuScope.Dispose();
        }
    }
}
