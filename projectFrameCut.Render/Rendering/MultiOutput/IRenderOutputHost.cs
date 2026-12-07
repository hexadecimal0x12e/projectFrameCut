using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;

namespace projectFrameCut.Render.Rendering;

/// <summary>
/// Receives the lower composition at render-output marker positions and turns it into independent
/// video outputs after composition (and, for deferred rendering, during video encoding).
/// </summary>
public interface IRenderOutputHost
{
    bool IsEnabled { get; }
    bool Contains(Guid markerId);

    /// <summary>Stores the lower composition for a marker. Ownership of <paramref name="lower"/> stays with the caller.</summary>
    void Capture(IClip marker, uint frame, IPicture lower, CancellationToken token);

    /// <summary>Signals that the main composition for a frame is complete. Frames are flushed in timeline order.</summary>
    void FrameComposed(uint frame);

    /// <summary>Flushes one frame. Used by deferred video writing, which already runs in timeline order.</summary>
    void FlushFrame(uint frame, CancellationToken token);

    /// <summary>Returns true when all active markers for the frame have a persisted capture.</summary>
    bool HasAllCapturesForFrame(uint frame);

    Task CompleteAsync(CancellationToken token);
    void Abort();
}

public sealed record RenderOutputTarget(
    Guid OutputId,
    string Name,
    string OutputPath,
    int Width,
    int Height,
    bool IncludeAudio,
    string? Encoder = null,
    string? PixelFormat = null,
    int FrameRate = 0,
    long? BitRate = null);
