using projectFrameCut.Drawing.Base;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

public sealed record FullDynamicFeedback(string StartInput, string FeedbackInput, string ConditionInput,
    string BodyOutput, string ExitOutput);

/// <summary>Capabilities interpreted by the full dynamic scheduler, independent of provider types.</summary>
public interface IFullDynamicSchedulingEffect
{
    FullDynamicFeedback? Feedback => null;
    bool HasSideEffects => false;
}

/// <summary>
/// Lightweight runtime hooks provided by the pipeline host inside <see cref="EffectExecutionContext.NodeServices"/>
/// for legacy <see cref="IEffect"/> adapters, mixture/position nodes, and picture lifecycle tracking.
/// </summary>
public interface IFullDynamicNodeRuntimeServices
{
    object? ComputeEffect(IEffect effect, EffectExecutionContext context);
    IPicture TrackPicture(IPicture picture);
    ClipPositionTuple GetInputPosition(string port);
    void UpdatePosition(ClipPositionTuple position, bool preserveAspect);
    object ReadSourcePicture();
    IPicture ReadUnderPicture();
    IAudioSamples<float> ReadSourceAudio();
    IAudioSamples<float> ReadUnderAudio();
    object? ReadClipValueEndpoint(IClipValueEndpointProvider endpoint);
}
