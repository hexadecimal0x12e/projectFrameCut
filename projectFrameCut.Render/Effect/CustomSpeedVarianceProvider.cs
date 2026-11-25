using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

public class CustomSpeedVarianceProvider : EffectProviderBase
{
    public const string ProviderTypeName = "CustomSpeedVariance";
    public const string FrameKey = "Frame";
    public const string DurationKey = "Duration";
    public const string UpstreamKey = "Upstream";
    public override string TypeName => ProviderTypeName;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.SpeedVarianceProvider;
    public override EffectTarget Target => EffectTarget.SpeedVariance;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.SpeedVariance];
    public override bool IsDeterministic => true;

    public CustomSpeedVarianceProvider()
    {
        Name = "Custom Speed";
        AnchorsBindingState[FrameKey] = ValueProviderFrameContext.SpeedFrameProviderId;
        AnchorsBindingState[DurationKey] = ValueProviderFrameContext.SpeedClipLengthProviderId;
    }

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
    {
        [FrameKey] = Field(FrameKey, EffectArgumentFieldType.Numeric | EffectArgumentFieldType.NotVisibleInEffectPanel, "0"),
        [DurationKey] = Field(DurationKey, EffectArgumentFieldType.UnsignedInteger | EffectArgumentFieldType.NotVisibleInEffectPanel, "0", min: "0", max: "2147483647"),
        [UpstreamKey] = Field(UpstreamKey, EffectArgumentFieldType.SpeedVariance | EffectArgumentFieldType.NotVisibleInEffectPanel, ""),
    };

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];

    internal static CustomSpeedVarianceEffect BuildGraph(IEffectProvider provider, IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        ValidateGraph(provider, providers);
        var graph = new InlineValueGraph(providers, cacheFrameHashes: false);
        graph.AddOwner();
        try
        {
            foreach (var (_, binding) in provider.EnumerateFieldBindings())
                if (EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var id, out _)
                    && id != IEffectProvider.InputAnchorGUID)
                    graph.GetEffects(id);
            var effect = CreateEffect(provider, graph);
            effect.ReleaseGraph = () => graph.ReleaseWhenIdle(() =>
            {
                foreach (var owned in graph.Effects.OfType<IDisposable>().Distinct()) owned.Dispose();
            });
            return effect;
        }
        catch
        {
            graph.ReleaseWhenIdle(() =>
            {
                foreach (var effect in graph.Effects.OfType<IDisposable>().Distinct()) effect.Dispose();
            });
            throw;
        }
    }

    internal static CustomSpeedVarianceEffect CreateEffect(IEffectProvider provider, InlineValueGraph graph)
    {
        var state = EffectProviderTypeState.Capture(provider);
        // Unbound inputs (e.g. Upstream) capture as null; a null parameter breaks IEffect.GetInfo.
        var parameters = state.Parameters.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!);
        foreach (var (key, binding) in provider.EnumerateFieldBindings())
        {
            if (key is not (FrameKey or DurationKey or UpstreamKey)) continue;
            if (binding == IEffectProvider.NoConnectionGUID.ToString())
            {
                parameters.Remove(key);
                continue;
            }
            // Each evaluation resolves the expression with the current speed frame and lengths.
            parameters[key] = (Func<object>)(() => graph.GetValue(binding)!);
        }
        return new CustomSpeedVarianceEffect { TypeName = provider.TypeName, Parameters = parameters, BindedEffectProvidingSystemID = provider.Id.ToString() };
    }

    internal static void ValidateGraph(IEffectProvider terminal, IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        void Visit(IEffectProvider provider)
        {
            if (visited.Contains(provider.Id)) return;
            if (!visiting.Add(provider.Id)) throw new InvalidOperationException("Custom speed graph contains a cycle.");
            if (provider != terminal && (!provider.IsDeterministic || !provider.Enabled
                || provider.Stage != terminal.Stage || !DynamicEffectBindings.CanInlineValue(provider, providers)
                || provider is IClipValueEndpointProvider))
                throw new InvalidOperationException($"Provider {provider.Id} cannot be evaluated in a custom speed graph.");
            foreach (var (_, binding) in provider.AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key)))
            {
                if (binding == IEffectProvider.NoConnectionGUID.ToString()) continue;
                if (binding == IEffectProvider.InputAnchorGUID.ToString()) continue;
                if (ValueProviderFrameContext.IsSpeedSource(binding)) continue;
                if (ValueProviderFrameContext.IsBuiltInSource(binding))
                    throw new InvalidOperationException("Custom speed graphs must use speed frame and length sources instead of render context sources.");
                if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var id, out _)
                    || !providers.TryGetValue(id, out var source))
                    throw new InvalidOperationException($"Missing custom speed source '{binding}'.");
                Visit(source);
            }
            visiting.Remove(provider.Id);
            visited.Add(provider.Id);
        }
        Visit(terminal);
    }
}

public sealed class CustomSpeedVarianceEffect : IDirectSpeedVarianceProvider, IDisposable
{
    public string TypeName { get; init; } = CustomSpeedVarianceProvider.ProviderTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Custom Speed";
    public string? BindedEffectProvidingSystemID { get; set; }
    public bool IsDeterministic => true;
    public Dictionary<string, object> Parameters { get; set; } = new();
    internal Action? ReleaseGraph { get; set; }
    private readonly Lock gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<(uint Length, uint? SourceLength), Task<SpeedVarianceFrameMap>> maps = new();
    private readonly List<Task> workers = new();
    private readonly List<CancellationTokenSource> cancellations = new();
    private readonly Lock scanGate = new();
    private bool disposed;

    public void Initialize() { }
    public IEffect WithParameters(Dictionary<string, object> parameters) => new CustomSpeedVarianceEffect { TypeName = TypeName, Parameters = parameters };
    public uint GetTargetFrame(uint sourceFrame) => throw new NotSupportedException("Custom speed maps timeline frames directly to source frames.");
    public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
        => GetFrameMap(length, sourceLength).GetSourceFrame(sourceFrame);
    public uint GetEffectiveLength(uint length) => GetFrameMap(length, null).Length;
    public uint GetEffectiveLength(uint length, uint? sourceLength) => GetFrameMap(length, sourceLength).Length;

    public SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength)
        => GetFrameMapAsync(length, sourceLength, ValueProviderFrameContext.CancellationToken).GetAwaiter().GetResult();

    public Task<SpeedVarianceFrameMap> GetFrameMapAsync(uint length, uint? sourceLength, CancellationToken token = default)
    {
        Task<SpeedVarianceFrameMap> task;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!maps.TryGetValue((length, sourceLength), out task!) || task.IsCanceled)
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
                cancellations.Add(cancellation);
                task = Task.Run(() => BuildMap(length, sourceLength, cancellation.Token, lifetime.Token));
                maps[(length, sourceLength)] = task;
                workers.RemoveAll(t => t.IsCompleted);
                workers.Add(task);
                foreach (var key in maps.Where(p => p.Value.IsCompleted && p.Key != (length, sourceLength)).Select(p => p.Key).ToArray())
                {
                    if (maps.Count <= 4) break;
                    maps.Remove(key);
                }
            }
        }
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    private SpeedVarianceFrameMap BuildMap(uint length, uint? sourceLength, CancellationToken buildToken, CancellationToken lifetimeToken)
    {
        try
        {
            buildToken.ThrowIfCancellationRequested();
            uint duration;
            lock (scanGate)
            {
                using var scope = ValueProviderFrameContext.PushSpeedFrame(0, length, sourceLength, buildToken);
                duration = ReadDuration(length);
            }

            var local = new SpeedVarianceFrameMap(duration, frame =>
            {
                lock (scanGate)
                {
                    lifetimeToken.ThrowIfCancellationRequested();
                    using var scope = ValueProviderFrameContext.PushSpeedFrame(frame, length, sourceLength, lifetimeToken);
                    return ReadSourceFrame(frame, sourceLength);
                }
            });

            var upstream = ReadUpstream();
            if (upstream is null) return local;

            uint last = duration == 0 ? 0 : duration - 1;
            if (upstream is IDirectSpeedVarianceProvider direct)
            {
                var up = direct.GetFrameMap(duration, sourceLength);
                return new SpeedVarianceFrameMap(up.Length, frame =>
                    local.GetSourceFrame(Math.Clamp(up.GetSourceFrame(frame), 0u, last)));
            }

            var upLength = ClipTiming.EffectiveDuration(duration, upstream, sourceLength);
            return new SpeedVarianceFrameMap(upLength, frame => local.GetSourceFrame(
                Math.Clamp(ClipTiming.SourceOffset(frame, duration, upstream, upLength, sourceLength), 0u, last)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Calculate custom speed {BindedEffectProvidingSystemID ?? Id}", nameof(CustomSpeedVarianceEffect));
            throw;
        }
    }

    internal void InspectFrame(uint frame, uint length, uint? sourceLength, Action<uint, uint> inspect, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var map = GetFrameMapAsync(length, sourceLength, token).GetAwaiter().GetResult();
        uint source = frame >= map.Length ? 0 : map.GetSourceFrame(frame);
        inspect(source, map.Length);
    }

    internal uint ReadDuration(uint length)
    {
        double value = Parameters.TryGetValue(CustomSpeedVarianceProvider.DurationKey, out var raw)
            ? Convert.ToDouble(Read(raw)) : length;
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0d || value > int.MaxValue)
            throw new InvalidOperationException("Custom speed Duration must be a finite, non-negative frame count.");
        return ClipTiming.RoundFrame(value);
    }

    internal uint ReadSourceFrame(uint frame, uint? sourceLength)
    {
        double value = Parameters.TryGetValue(CustomSpeedVarianceProvider.FrameKey, out var source)
            ? Convert.ToDouble(Read(source) ?? throw new InvalidOperationException("Custom speed Frame is missing.")) : frame;
        uint mapped = ClipTiming.RoundFrame(value);
        if (sourceLength.HasValue && mapped >= sourceLength.Value)
            throw new InvalidOperationException($"Custom speed source frame {mapped} at timeline frame {frame} exceeds available source length {sourceLength}.");
        return mapped;
    }

    internal ISpeedVarianceProvider? ReadUpstream()
        => Parameters.TryGetValue(CustomSpeedVarianceProvider.UpstreamKey, out var raw)
            ? Read(raw) as ISpeedVarianceProvider : null;

    private static object? Read(object value) => value is Func<object> getter ? getter() : value;

    public void Dispose()
    {
        Task? task;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            task = workers.Count == 0 ? null : Task.WhenAll(workers);
        }
        void Release()
        {
            ReleaseGraph?.Invoke();
            foreach (var cancellation in cancellations) cancellation.Dispose();
            lifetime.Dispose();
        }
        if (task is null) Release();
        else _ = task.ContinueWith(t =>
        {
            if (t.IsFaulted) _ = t.Exception;
            Release();
        }, TaskScheduler.Default);
    }
}
