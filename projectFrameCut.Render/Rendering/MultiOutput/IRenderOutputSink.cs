using projectFrameCut.Drawing.Base;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Rendering;

internal interface IRenderOutputSink
{
    int WrittenFrames { get; }
    void Append(IPicture picture, IAudioSamples<float>? audio, CancellationToken token);
    Task CompleteAsync(CancellationToken token);
    void Abort();
}
