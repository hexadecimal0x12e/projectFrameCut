using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Globalization;

namespace projectFrameCut.Render.Sources;

public abstract class WaveformAudioSourceBase : IVirtualAudioSource
{
    private const string StorePrefix = "__Waveform_";
    private static readonly IReadOnlyDictionary<string, object> NoArguments = new Dictionary<string, object>();

    private readonly float defaultDutyCycle;
    private bool disposed;
    private int samplePerSecond;
    private int channelCount;
    private double phase;
    private double phaseIncrement;
    private double amplitude;
    private double dutyCycle;

    protected WaveformAudioSourceBase(float defaultDutyCycle = 0.5f) => this.defaultDutyCycle = defaultDutyCycle;

    public abstract string TypeName { get; }
    protected virtual bool UsesDutyCycle => false;
    public bool IsDeterministic => true;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    protected double DutyCycle => dutyCycle;

    public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
    {
        get
        {
            var fields = new Dictionary<string, ClipArgumentFieldDescriptor>
            {
                ["Frequency"] = FloatField("Frequency", "440", "0", "20000"),
                ["Amplitude"] = FloatField("Amplitude", "0.5", "0", "1"),
                ["Phase"] = FloatField("Phase", "0", "0", "360"),
            };
            if (UsesDutyCycle)
                fields["DutyCycle"] = FloatField("DutyCycle", defaultDutyCycle.ToString(CultureInfo.InvariantCulture), "0.01", "0.99");
            return fields;
        }
    }

    private static ClipArgumentFieldDescriptor FloatField(string id, string defaultValue, string min, string max) => new()
    {
        Id = id,
        DisplayName = id,
        FieldType = EffectArgumentFieldType.Numeric,
        DefaultValue = defaultValue,
        MinValue = min,
        MaxValue = max,
        FromPlugin = InternalPluginBase.InternalPluginBaseID,
        Evaluation = ClipArgumentEvaluation.Initialization,
        ReadValue = clip => clip.ExtraData?.TryGetValue(StorePrefix + id, out var raw) == true
            && EffectParamConvert.TryConvertToFloat(raw, out float value)
                ? value : float.Parse(defaultValue, CultureInfo.InvariantCulture),
        WriteValue = (clip, value) =>
        {
            var converted = EffectFieldTypes.ConvertInput(EffectArgumentFieldType.Numeric, value) ?? value;
            (clip.ExtraData ??= new())[StorePrefix + id] = converted;
        },
    };

    public void Init(int samplePerSecond, int channelCount, uint targetDuration) =>
        Init(samplePerSecond, channelCount, targetDuration, NoArguments);

    public void Init(int samplePerSecond, int channelCount, uint targetDuration, IReadOnlyDictionary<string, object> arguments)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplePerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);
        arguments ??= NoArguments;
        this.samplePerSecond = samplePerSecond;
        this.channelCount = channelCount;
        double frequency = Math.Clamp(ReadArgument(arguments, "Frequency", 440f), 0, samplePerSecond / 2d);
        amplitude = Math.Clamp(ReadArgument(arguments, "Amplitude", 0.5f), 0, 1);
        dutyCycle = Math.Clamp(ReadArgument(arguments, "DutyCycle", defaultDutyCycle), 0.01f, 0.99f);
        phase = ReadArgument(arguments, "Phase", 0) * Math.PI / 180d;
        phaseIncrement = Math.PI * 2 * frequency / samplePerSecond;
    }

    private static float ReadArgument(IReadOnlyDictionary<string, object> arguments, string id, float fallback)
        => arguments.TryGetValue(id, out var raw) && EffectParamConvert.TryConvertToFloat(raw, out float value) ? value : fallback;

    public IAudioSamples Generate(uint startIndex, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (samplePerSecond <= 0 || channelCount <= 0) throw new InvalidOperationException("The virtual audio source is not initialized.");
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);

        var channels = new float[channelCount][];
        double start = phase + startIndex * phaseIncrement;
        for (int c = 0; c < channelCount; c++)
        {
            var samples = channels[c] = new float[sampleCount];
            double p = start;
            for (int i = 0; i < sampleCount; i++, p += phaseIncrement)
                samples[i] = (float)(amplitude * Sample(p));
        }
        return new FloatAudioSamples { Channels = channels, SampleCount = sampleCount, SamplePerSecond = samplePerSecond };
    }

    protected abstract double Sample(double phase);

    protected double Fraction(double phase)
    {
        double cycles = phase / (Math.PI * 2);
        return cycles - Math.Floor(cycles);
    }

    public void Dispose()
    {
        disposed = true;
        channelCount = 0;
        samplePerSecond = 0;
    }
}

public sealed class SineWaveAudioSource : WaveformAudioSourceBase
{
    public override string TypeName => "SineWave";
    protected override double Sample(double phase) => Math.Sin(phase);
}

public sealed class SquareWaveAudioSource : WaveformAudioSourceBase
{
    public override string TypeName => "SquareWave";
    protected override bool UsesDutyCycle => true;
    protected override double Sample(double phase) => Fraction(phase) < DutyCycle ? 1 : -1;
}

public sealed class TriangleWaveAudioSource : WaveformAudioSourceBase
{
    public override string TypeName => "TriangleWave";
    protected override double Sample(double phase)
    {
        double t = Fraction(phase);
        return t < 0.25 ? 4 * t : t < 0.75 ? 2 - 4 * t : 4 * t - 4;
    }
}

public sealed class SawtoothWaveAudioSource : WaveformAudioSourceBase
{
    public override string TypeName => "SawtoothWave";
    protected override double Sample(double phase) => 2 * Fraction(phase / (Math.PI * 2) + 0.5) - 1;
}

public sealed class PulseWaveAudioSource : WaveformAudioSourceBase
{
    public PulseWaveAudioSource() : base(0.25f) { }
    public override string TypeName => "PulseWave";
    protected override bool UsesDutyCycle => true;
    protected override double Sample(double phase) => Fraction(phase) < DutyCycle ? 1 : -1;
}
