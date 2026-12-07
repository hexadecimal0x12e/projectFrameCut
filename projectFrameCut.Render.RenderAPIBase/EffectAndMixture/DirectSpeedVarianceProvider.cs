namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

/// <summary>Maps clip-local timeline frames directly to source offsets, in project frames.</summary>
public interface IDirectSpeedVarianceProvider : ISpeedVarianceProvider
{
    SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength);

    /// <summary>
    /// Gets the frame map without blocking the caller when the implementation evaluates custom expressions asynchronously.
    /// </summary>
    public System.Threading.Tasks.Task<SpeedVarianceFrameMap> GetFrameMapAsync(
        uint length, uint? sourceLength, System.Threading.CancellationToken token = default)
        => System.Threading.Tasks.Task.FromResult(GetFrameMap(length, sourceLength));
}

public static class SpeedVarianceComposition
{
    public static ISpeedVarianceProvider Compose(ISpeedVarianceProvider current, ISpeedVarianceProvider? input)
        => input is null ? current : new ComposedSpeedVarianceProvider(current, input);

    private sealed class ComposedSpeedVarianceProvider(ISpeedVarianceProvider current, ISpeedVarianceProvider input) : IDirectSpeedVarianceProvider
    {
        public bool IsDeterministic => current.IsDeterministic && input.IsDeterministic;
        public string FromPlugin => current.FromPlugin;
        public string TypeName => current.TypeName;
        public string Name { get => current.Name; set => current.Name = value; }
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string? BindedEffectProvidingSystemID { get; set; }
        public Dictionary<string, object> Parameters { get; } = [];

        public void Initialize() { }
        public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException();
        public uint GetTargetFrame(uint sourceFrame) => throw new NotSupportedException("A clip length is required.");
        public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
            => input.GetTargetFrame(current.GetTargetFrame(sourceFrame, length, sourceLength), length, sourceLength);
        public uint GetEffectiveLength(uint length) => GetFrameMap(length, null).Length;
        public uint GetEffectiveLength(uint length, uint? sourceLength) => GetFrameMap(length, sourceLength).Length;
        public SpeedVarianceFrameMap GetFrameMap(uint length, uint? sourceLength)
        {
            var inputMap = GetMap(input, length, sourceLength);
            var currentMap = GetMap(current, inputMap.Length, sourceLength);
            return new(currentMap.Length, frame => inputMap.GetSourceFrame(currentMap.GetSourceFrame(frame)),
                inputMap.GetSourceFrameStep(0));
        }

        private static SpeedVarianceFrameMap GetMap(ISpeedVarianceProvider provider, uint length, uint? sourceLength)
        {
            if (provider is IDirectSpeedVarianceProvider direct) return direct.GetFrameMap(length, sourceLength);
            uint duration = provider.GetEffectiveLength(length, sourceLength);
            return new(duration, frame => provider.GetTargetFrame(frame, length, sourceLength));
        }
    }
}


public sealed class SpeedVarianceFrameMap
{
    private readonly Func<uint, uint> getSourceFrame;
    private readonly double singleFrameStep;
    public uint Length { get; }

    public SpeedVarianceFrameMap(uint[] frames) : this((uint)frames.Length, frame => frames[checked((int)frame)]) { }

    public SpeedVarianceFrameMap(uint length, Func<uint, uint> getSourceFrame, double singleFrameStep = 1)
    {
        Length = length;
        this.getSourceFrame = getSourceFrame;
        this.singleFrameStep = singleFrameStep;
    }

    public uint GetSourceFrame(uint frame) => frame < Length ? getSourceFrame(frame) : throw new ArgumentOutOfRangeException(nameof(frame));
    public double GetSourceFrameStep(uint frame) => frame + 1 < Length
        ? (double)GetSourceFrame(frame + 1) - GetSourceFrame(frame)
        : frame > 0 ? (double)GetSourceFrame(frame) - GetSourceFrame(frame - 1) : singleFrameStep;
}
    
