using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

/// <summary>Evaluates the audio graph of a clip's Composition stage.</summary>
public interface IAudioCompositionPipeline
{
    bool HasAudioComposition { get; }
    IAudioSamples<float> EvaluateAudio(IClip clip, uint frame, IAudioSamples<float> upper, IAudioSamples<float> lower, CancellationToken token);
}
