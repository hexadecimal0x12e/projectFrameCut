using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

internal static class SpeedVarianceChain
{
    public static IEffect[] BuildProviderEffects(IEffectProvider provider, InlineValueGraph graph)
    {
        var local = EffectBindingHelper.BuildProviderEffects(provider, graph.Types);
        if (local.Length != 1 || local[0] is not ISpeedVarianceProvider speed) return local;

        var upstream = provider.EnumerateFieldBindings()
            .Where(p => p.Key == CustomSpeedVarianceProvider.UpstreamKey)
            .Select(p => p.Value)
            .FirstOrDefault(p => p != IEffectProvider.NoConnectionGUID.ToString());
        if (string.IsNullOrWhiteSpace(upstream)) return local;

        if (EffectProviderOutputExtensions.TryParseOutputSourceId(upstream, out var id, out _)
            && id != IEffectProvider.InputAnchorGUID)
            graph.GetEffects(id);
        return [new ChainedSpeedVarianceEffect(speed, () => graph.GetValue(upstream) as ISpeedVarianceProvider)];
    }

    public static ISpeedVarianceProvider BuildTerminal(IEffectProvider provider, IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        var graph = new InlineValueGraph(providers, cacheFrameHashes: false);
        graph.AddOwner();
        try
        {
            var effects = BuildProviderEffects(provider, graph);
            var result = effects.Length == 1 ? effects[0] as ISpeedVarianceProvider : null;
            if (result is null)
                throw new InvalidOperationException($"Provider {provider.Id} did not produce a speed provider.");

            var wrapped = result as ChainedSpeedVarianceEffect
                ?? new ChainedSpeedVarianceEffect(result, null);
            wrapped.ReleaseGraph = () => graph.ReleaseWhenIdle(() =>
            {
                foreach (var owned in graph.Effects.OfType<IDisposable>().Distinct()) owned.Dispose();
            });
            return wrapped;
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
}

public sealed class ChainedSpeedVarianceEffect : IDirectSpeedVarianceProvider, IDisposable
{
    private readonly ISpeedVarianceProvider local;
    private readonly Func<ISpeedVarianceProvider?>? upstream;
    private readonly Lock mapGate = new();
    private readonly Dictionary<(uint Length, uint? SourceLength), System.Threading.Tasks.Task<SpeedVarianceFrameMap>> maps = new();

    public ChainedSpeedVarianceEffect(ISpeedVarianceProvider local, Func<ISpeedVarianceProvider?>? upstream)
    {
        this.local = local;
        this.upstream = upstream;
        TypeName = local.TypeName;
        Name = local.Name;
        FromPlugin = local.FromPlugin;
        Id = local.Id;
        BindedEffectProvidingSystemID = local.BindedEffectProvidingSystemID;
    }

    public string TypeName { get; }
    public string Name { get; set; }
    public string FromPlugin { get; }
    public string Id { get; set; }
    public string? BindedEffectProvidingSystemID { get; set; }
    public bool IsDeterministic => local.IsDeterministic;
    public Dictionary<string, object> Parameters { get; set; } = new();
    internal Action? ReleaseGraph { get; set; }

    public void Initialize() => local.Initialize();
    public IEffect WithParameters(Dictionary<string, object> parameters)
        => new ChainedSpeedVarianceEffect(local.WithParameters(parameters) as ISpeedVarianceProvider ?? local, upstream);
    public uint GetTargetFrame(uint sourceFrame) => local.GetTargetFrame(sourceFrame);
    public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
        => GetFrameMap(length, sourceLength).GetSourceFrame(sourceFrame);
    public uint GetEffectiveLength(uint length) => GetFrameMap(length, null).Length;
    public uint GetEffectiveLength(uint length, uint? sourceLength) => GetFrameMap(length, sourceLength).Length;

    public SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength)
    {
        var localMap = local is IDirectSpeedVarianceProvider direct
            ? direct.GetFrameMap(length, sourceLength)
            : BuildMap(local, length, sourceLength);
        var up = upstream?.Invoke();
        if (up is null) return localMap;

        uint last = localMap.Length == 0 ? 0 : localMap.Length - 1;
        if (up is IDirectSpeedVarianceProvider upstreamDirect)
        {
            var upstreamMap = upstreamDirect.GetFrameMap(localMap.Length, sourceLength);
            return new SpeedVarianceFrameMap(upstreamMap.Length, frame =>
                localMap.GetSourceFrame(Math.Clamp(upstreamMap.GetSourceFrame(frame), 0u, last)));
        }

        var upstreamLength = ClipTiming.EffectiveDuration(localMap.Length, up, sourceLength);
        return new SpeedVarianceFrameMap(upstreamLength, frame => localMap.GetSourceFrame(
            Math.Clamp(ClipTiming.SourceOffset(frame, localMap.Length, up, upstreamLength, sourceLength), 0u, last)));
    }

    public System.Threading.Tasks.Task<SpeedVarianceFrameMap> GetFrameMapAsync(
        uint length, uint? sourceLength, System.Threading.CancellationToken token = default)
    {
        System.Threading.Tasks.Task<SpeedVarianceFrameMap> task;
        lock (mapGate)
        {
            if (!maps.TryGetValue((length, sourceLength), out task!) || task.IsCanceled)
            {
                task = System.Threading.Tasks.Task.Run(() => GetFrameMap(length, sourceLength), token);
                maps[(length, sourceLength)] = task;
                if (maps.Count > 4)
                    foreach (var key in maps.Where(p => p.Value.IsCompleted && p.Key != (length, sourceLength))
                        .Select(p => p.Key).Take(maps.Count - 4).ToArray())
                        maps.Remove(key);
            }
        }
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    private static SpeedVarianceFrameMap BuildMap(ISpeedVarianceProvider provider, uint length, uint? sourceLength)
    {
        uint effective = ClipTiming.EffectiveDuration(length, provider, sourceLength);
        return new SpeedVarianceFrameMap(effective, frame =>
            ClipTiming.SourceOffset(frame, length, provider, effective, sourceLength));
    }

    public void Dispose()
    {
        if (local is IDisposable disposable) disposable.Dispose();
        ReleaseGraph?.Invoke();
    }
}
