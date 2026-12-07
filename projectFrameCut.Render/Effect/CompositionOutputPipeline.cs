using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;

namespace projectFrameCut.Render.Effect;

/// <summary>
/// Exposes the value and picture terminals of a Composition-stage graph without going through
/// the two-picture <see cref="projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IMixture"/> API.
/// Render-output markers use the lower composition as their single input.
/// </summary>
public interface ICompositionOutputPipeline
{
    bool ShouldRender(IClip clip, uint frame);
    object? EvaluateOutputValue(IClip clip, uint frame, string field, CancellationToken token);
    IPicture ProcessCompositionInput(IPicture input, IPicture.PicturePixelMode pixelMode, int width, int height);
}
