using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

internal sealed class FullDynamicMixturePipeline(FullDynamicEffectPipeline graph) : IMixture, ICompositionOutputPipeline, IAudioCompositionPipeline, IDisposable
{
    public bool ShouldRender(IClip clip, uint frame) => graph.ShouldRender(clip, frame);
    public bool HasAudioComposition => graph.HasAudioComposition;

    public IAudioSamples<float> EvaluateAudio(IClip clip, uint frame, IAudioSamples<float> upper, IAudioSamples<float> lower, CancellationToken token)
        => (IAudioSamples<float>)graph.EvaluateContent(upper, clip, frame, 1, 1, 1, 1, clip.PositionTuple,
            cancellationToken: token, afterNode: ValueProviderFrameContext.NodeObserver, requestedOutput: RenderOutputProvider.AudioKey,
            underAudio: lower).Content;

    public object? EvaluateOutputValue(IClip clip, uint frame, string field, CancellationToken token)
        => graph.EvaluateRenderValue(clip, frame, field, token: token);

    public IPicture ProcessCompositionInput(IPicture input, IPicture.PicturePixelMode pixelMode, int width, int height)
        => Mix(input, input, pixelMode, 0, 0, width, height);

    public bool IsDeterministic => graph.IsDeterministic;
    public bool AcceptsHwAccelPictures => true;
    public string TypeName => "__FullDynamicMixturePipeline__";
    public string FromPlugin => graph.FromPlugin;
    public string Id { get => graph.Id; set => graph.Id = value; }
    public string Name { get => graph.Name; set => graph.Name = value; }
    public bool Enabled { get => graph.Enabled; set => graph.Enabled = value; }
    public int Index { get => graph.Index; set => graph.Index = value; }
    public int RelativeWidth { get => graph.RelativeWidth; set => graph.RelativeWidth = value; }
    public int RelativeHeight { get => graph.RelativeHeight; set => graph.RelativeHeight = value; }
    public string? BindedEffectProvidingSystemID { get; set; } = "__FullDynamicMixturePipeline__";
    public EffectImplementType ImplementType => graph.ImplementType;
    public Dictionary<string, object> Parameters => graph.Parameters;
    public bool IsReorderable => false;
    public IEnumerable<IEffect> NodeEffects => graph.NodeEffects;
    public void Initialize() => graph.Initialize();
    public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException("Rebuild the provider graph instead.");
    public IPicture Mix(IPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode targetPPB, int targetWidth, int targetHeight)
    {
        if (!graph.HasPictureComposition)
            return EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, basePicture, layers, targetPPB, targetWidth, targetHeight);
        IPicture? current = basePicture is null ? null : EffectPictureProcessing.Copy(basePicture);
        bool ownsCurrent = current is not null;
        try
        {
            if (current is null)
            {
                current = PictureFP16.GenerateSolidColor(targetWidth, targetHeight, Half.Zero, Half.Zero, Half.Zero, Half.Zero);
                ownsCurrent = true;
            }
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                var next = EvaluateLayer(current, layer, targetPPB, targetWidth, targetHeight);
                if (ownsCurrent) current.Dispose();
                current = next;
                ownsCurrent = true;
            }
            var result = current;
            current = null;
            return result;
        }
        finally
        {
            if (ownsCurrent) current?.Dispose();
        }
    }

    public IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB) =>
        Mix(basePicture, topPicture, targetPPB, 0, 0, basePicture.Width, basePicture.Height);

    public IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB,
        int topStartX, int topStartY, int targetWidth, int targetHeight)
        => EvaluateLayer(basePicture, new MixtureLayer(topPicture, new(topStartX, topStartY, topPicture.Width, topPicture.Height, false)), targetPPB, targetWidth, targetHeight);

    private IPicture EvaluateLayer(IPicture basePicture, MixtureLayer layer, IPicture.PicturePixelMode targetPPB, int targetWidth, int targetHeight)
    {
        if (!graph.HasPictureComposition)
            return EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, basePicture, [layer], targetPPB, targetWidth, targetHeight);
        var pos = layer.Position;
        var effectivePos = new ClipPositionTuple(pos.TargetX, pos.TargetY,
            pos.TargetWidth > 0 ? pos.TargetWidth : layer.Picture.Width,
            pos.TargetHeight > 0 ? pos.TargetHeight : layer.Picture.Height,
            false, pos.Rotation, pos.Opacity);
        var result = graph.EvaluateContent(layer.Picture, ValueProviderFrameContext.CurrentClip,
            (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f),
            targetWidth, targetHeight, targetWidth, targetHeight,
            effectivePos,
            cancellationToken: ValueProviderFrameContext.CancellationToken,
            afterNode: ValueProviderFrameContext.NodeObserver, underPicture: basePicture, mixturePixelMode: targetPPB);
        var picture = (IPicture)result.Content;
        if (ReferenceEquals(picture, layer.Picture) || ReferenceEquals(picture, basePicture)) picture = EffectPictureProcessing.Copy(picture);
        var outPos = result.Position;
        bool identityOut = outPos.TargetX == 0 && outPos.TargetY == 0 && picture.Width == targetWidth && picture.Height == targetHeight
            && Math.Abs(outPos.Rotation % 360f) < 0.0001f && (float.IsNaN(outPos.Opacity) || outPos.Opacity >= 1f);
        if (identityOut)
            return picture;
        try
        {
            return EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, null,
                [new MixtureLayer(picture, outPos, layer.PreserveAspect)], targetPPB, targetWidth, targetHeight);
        }
        finally { picture.Dispose(); }
    }

    public void Dispose() => graph.Dispose();
}
