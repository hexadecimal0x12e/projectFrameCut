using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Sources;

/// <summary>
/// A virtual video source that always generates transparent frames.
/// </summary>
public sealed class EmptyVirtualVideoSource : IVirtualVideoSource
{
    private bool disposed;
    private int width = 1;
    private int height = 1;

    public string TypeName => nameof(EmptyVirtualVideoSource);
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public bool IsDeterministic => true;

    public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        this.width = width;
        this.height = height;
    }

    public IPicture Generate(uint index, bool hasAlpha)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return PictureFP16.GenerateSolidColor(width, height, Half.Zero, Half.Zero, Half.Zero, Half.Zero);
    }

    public void Dispose() => disposed = true;
}

/// <summary>
/// A virtual audio source that always generates silent samples.
/// </summary>
public sealed class EmptyVirtualAudioSource : IVirtualAudioSource
{
    private bool disposed;
    private int samplePerSecond;
    private int channelCount;

    public string TypeName => nameof(EmptyVirtualAudioSource);
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public bool IsDeterministic => true;

    public void Init(int samplePerSecond, int channelCount, uint targetDuration)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplePerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);
        this.samplePerSecond = samplePerSecond;
        this.channelCount = channelCount;
    }

    public IAudioSamples Generate(uint startIndex, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (samplePerSecond <= 0 || channelCount <= 0)
            throw new InvalidOperationException("The virtual audio source is not initialized.");
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);
        var channels = new float[channelCount][];
        for (int c = 0; c < channelCount; c++)
            channels[c] = new float[sampleCount];
        return new FloatAudioSamples { Channels = channels, SampleCount = sampleCount, SamplePerSecond = samplePerSecond };
    }

    public void Dispose()
    {
        disposed = true;
        samplePerSecond = 0;
        channelCount = 0;
    }
}
