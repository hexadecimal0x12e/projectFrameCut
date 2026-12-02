using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

internal readonly record struct SpeedVarianceQuery(uint Frame, uint Length, uint? SourceLength, CancellationToken Token);

internal sealed class SpeedVarianceStage : IDirectSpeedVarianceProvider, IDisposable
{
    internal sealed class InputProvider : ClassicSpeedVarianceProvider { }

    internal const string EffectKey = "__SpeedVarianceStage__";
    private readonly Func<SpeedVarianceQuery, string?, object?> evaluate;
    private readonly IDisposable graph;
    private readonly Lock sync = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<(uint, uint?), Task<SpeedVarianceFrameMap>> maps = [];
    private bool disposed;

    private SpeedVarianceStage(IEffectProvider terminal, IDisposable graph,
        Func<SpeedVarianceQuery, string?, object?> evaluate, bool deterministic)
    {
        this.graph = graph;
        this.evaluate = evaluate;
        TypeName = terminal.TypeName;
        FromPlugin = terminal.FromPlugin;
        Name = terminal.Name;
        BindedEffectProvidingSystemID = terminal.Id.ToString();
        IsDeterministic = deterministic;
    }

    public string TypeName { get; }
    public string FromPlugin { get; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; }
    public string? BindedEffectProvidingSystemID { get; set; }
    public bool IsDeterministic { get; }
    public Dictionary<string, object> Parameters { get; } = [];
    public void Initialize() { }
    public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException("Rebuild the speed stage graph.");
    public uint GetTargetFrame(uint sourceFrame) => throw new NotSupportedException("The speed graph requires a clip length.");
    public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
        => GetFrameMap(length, sourceLength).GetSourceFrame(sourceFrame);
    public uint GetEffectiveLength(uint length) => GetEffectiveLength(length, null);
    public uint GetEffectiveLength(uint length, uint? sourceLength) => GetFrameMap(length, sourceLength).Length;

    public SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength)
        => GetFrameMapAsync(length, sourceLength, ValueProviderFrameContext.CancellationToken).GetAwaiter().GetResult();

    public Task<SpeedVarianceFrameMap> GetFrameMapAsync(uint length, uint? sourceLength, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<SpeedVarianceFrameMap>(token);
        Task<SpeedVarianceFrameMap> task;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var key = (length, sourceLength);
            if (!maps.TryGetValue(key, out task!))
            {
                var lifetimeToken = lifetime.Token;
                task = maps[key] = Task.Run(() => EvaluateMap(length, sourceLength, lifetimeToken), lifetimeToken);
                if (maps.Count > 4)
                    foreach (var old in maps.Where(p => p.Key != key && p.Value.IsCompleted)
                        .Select(p => p.Key).Take(maps.Count - 4).ToArray()) maps.Remove(old);
            }
        }
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    internal SpeedVarianceFrameMap EvaluateMap(uint length, uint? sourceLength, CancellationToken token)
    {
        using var scope = ValueProviderFrameContext.PushSpeedFrame(0, length, sourceLength, token);
        var speed = evaluate(new(0, length, sourceLength, token), null) as ISpeedVarianceProvider
            ?? throw new InvalidOperationException("The speed graph output must be a speed provider.");
        return GetMap(speed, length, sourceLength);
    }

    internal static SpeedVarianceFrameMap GetMap(ISpeedVarianceProvider? speed, uint length, uint? sourceLength)
    {
        if (speed is IDirectSpeedVarianceProvider direct) return direct.GetFrameMap(length, sourceLength);
        uint duration = ClipTiming.EffectiveDuration(length, speed, sourceLength);
        return new(duration, frame => ClipTiming.SourceOffset(frame, length, speed, duration, sourceLength));
    }

    internal static ISpeedVarianceProvider? Create(IEnumerable<IEffectProvider> providers, IEnumerable<IEffect> effects,
        EffectFieldTypeResolution types, IDisposable graph, Func<SpeedVarianceQuery, string?, object?> evaluate)
    {
        var terminal = providers.FirstOrDefault(p => p.Stage == EffectStage.SpeedVariance && p.Enabled && p.IsFinalOutputSource());
        if (terminal is null)
        {
            graph.Dispose();
            return null;
        }
        var terminalEffects = effects.Where(e => e.BindedEffectProvidingSystemID == terminal.Id.ToString()).ToArray();
        if (terminalEffects is [ISpeedVarianceProvider native] && !terminal.EnumerateFieldBindings().Any()
            && (native.GetType() == typeof(ClassicSpeedVarianceProvider) || native is ReverseSpeedVarianceProvider))
        {
            native.Initialize();
            graph.Dispose();
            return native;
        }
        foreach (var converter in effects.OfType<CustomToSpeedVarianceEffect>())
            converter.Bind(types.GetContext(Guid.Parse(converter.BindedEffectProvidingSystemID!)).State, evaluate);
        return new SpeedVarianceStage(terminal, graph, evaluate,
            providers.All(p => p.Stage != EffectStage.SpeedVariance || !p.Enabled || p.IsDeterministic)
                && effects.All(e => e.IsDeterministic));
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            maps.Clear();
        }
        lifetime.Cancel();
        graph.Dispose();
        lifetime.Dispose();
    }
}
