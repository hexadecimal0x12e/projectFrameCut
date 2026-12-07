using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

public static class ClipPreviewRenderer
{
    public static IPicture? Render(IClip clip, IReadOnlyList<IClip> allClips, int canvasWidth, int canvasHeight, int projectWidth, int projectHeight, uint frameIndex, CancellationToken token, IPicture.PicturePixelMode pixelMode, bool beforeLayout = false, bool initializeClips = true, bool keepHwAccelPicture = false, bool canvasOutput = false, bool ignoreMixture = false)
    {
        if (FrameHashContext.Current is { } context)
            return context.ReadPicture((typeof(ClipPreviewRenderer), clip.Id, frameIndex, canvasWidth, canvasHeight,
                projectWidth, projectHeight, pixelMode.Value, beforeLayout, keepHwAccelPicture, canvasOutput, ignoreMixture),
                () => RenderCore(clip, allClips, canvasWidth, canvasHeight, projectWidth, projectHeight, frameIndex,
                    token, pixelMode, beforeLayout, initializeClips, keepHwAccelPicture, canvasOutput, ignoreMixture));
        return RenderCore(clip, allClips, canvasWidth, canvasHeight, projectWidth, projectHeight, frameIndex,
            token, pixelMode, beforeLayout, initializeClips, keepHwAccelPicture, canvasOutput, ignoreMixture);
    }

    private static IPicture? RenderCore(IClip clip, IReadOnlyList<IClip> allClips, int canvasWidth, int canvasHeight,
        int projectWidth, int projectHeight, uint frameIndex, CancellationToken token, IPicture.PicturePixelMode pixelMode,
        bool beforeLayout, bool initializeClips, bool keepHwAccelPicture, bool canvasOutput, bool ignoreMixture)
    {
        token.ThrowIfCancellationRequested();
        if (clip is RenderOutputClip marker)
            return RenderOutputPreview(marker, allClips, canvasWidth, canvasHeight, projectWidth, projectHeight, frameIndex, token, pixelMode);

        using var project = ValueProviderFrameContext.ProjectFrameCount is null
            ? ValueProviderFrameContext.PushProject(ValueProviderFrameContext.GetTimelineFrameCount(allClips)) : null;
        canvasOutput |= ProjectReferenceRuntime.IsCanvasClip(clip);
        using var maskScope = MaskFrameContext.Open(allClips, frameIndex, canvasWidth, canvasHeight,
            projectWidth, projectHeight, pixelMode, token);
        using var endpoints = ClipValuePassThrough.Open(allClips, frameIndex, canvasWidth, canvasHeight,
            projectWidth, projectHeight, pixelMode, token);
        using var endpointClip = ClipValueFrameContext.Current?.EnterClip(clip.Id, independent: true);
        if (initializeClips && !ClipArgumentBinding.IsFrameCopy(clip) && !ClipArgumentBinding.TryGetFrame(clip, frameIndex, out _))
        {
            try
            {
                ClipInitializationFailure.Clear(clip);
                clip.ReInit(pixelMode);
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(clip, "ResolveBinding", ex);
            }
        }

        clip = ClipArgumentBinding.InitializeFrame(clip, frameIndex);
        using var context = ValueProviderFrameContext.PushFrame(frameIndex,
            Math.Clamp(((float)frameIndex - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1), false, token);
        var sourceWidth = ResolveDimension(clip.TargetWidth, projectWidth, canvasWidth);
        var sourceHeight = ResolveDimension(clip.TargetHeight, projectHeight, canvasHeight);
        bool transform = !beforeLayout && TransformProcessing.HasActiveTransform(clip, allClips, frameIndex);
        if (!ClipArgumentBinding.ShouldRender(clip))
            return Timeline.CreateTransparentFrame(transform ? canvasWidth : sourceWidth, transform ? canvasHeight : sourceHeight, pixelMode);
        if (!beforeLayout && !ignoreMixture && PreviewRenderComposer.RequiresBackdrop(clip))
        {
            var lower = allClips.Where(c => c.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip)
                && ClipLayerOrder.BottomToTop.Compare(c, clip) < 0).Append(clip).ToArray();
            return Timeline.MixtureLayers(Timeline.GetFramesInOneFrame(lower, frameIndex, canvasWidth, canvasHeight,
                pixelMode, projectWidth, projectHeight, initializeClips: initializeClips), frameIndex, canvasWidth, canvasHeight,
                (int)pixelMode, projectRelativeWidth: projectWidth, projectRelativeHeight: projectHeight,
                transparentBackground: true, disposeIntermediateFrames: true, cancellationToken: token,
                allClips: allClips, keepHwAccelPicture: keepHwAccelPicture);
        }
        if (transform)
            return TransformProcessing.RenderCanvas(clip, allClips, frameIndex, canvasWidth, canvasHeight, projectWidth, projectHeight, pixelMode,
                initializeClips: initializeClips, keepHwAccelPicture: keepHwAccelPicture);
        IPicture? frame;
        try
        {
            if (ClipInitializationFailure.IsMarked(clip))
            {
                frame = ClipInitializationFailure.CreateFallbackFrame(sourceWidth, sourceHeight, pixelMode, clip.ExtraData);
            }
            else
            {
                var actualFrame = clip.GetRelativeFrameIndex(frameIndex) ?? clip.StartFrame + clip.GetEffectiveDuration();
                frame = VideoClipRotation.ReadFrame(clip, actualFrame, sourceWidth, sourceHeight, pixelMode);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            ClipInitializationFailure.Mark(clip, "SourceReading", ex);
            frame = ClipInitializationFailure.CreateFallbackFrame(sourceWidth, sourceHeight, pixelMode, clip.ExtraData);
        }

        if (frame is null) return null;

        OneFrame oneFrame;
        try
        {
            oneFrame = new OneFrame(frameIndex, clip, frame, resolveEffects: false);
        }
        catch (Exception ex)
        {
            ClipInitializationFailure.Mark(clip, "ResolveEffect", ex);
            try { frame.Dispose(); } catch { }
            frame = ClipInitializationFailure.CreateFallbackFrame(sourceWidth, sourceHeight, pixelMode, clip.ExtraData);
            oneFrame = new OneFrame(frameIndex, clip, frame, resolveEffects: false);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            return Timeline.MixtureLayers([oneFrame], frameIndex, canvasWidth, canvasHeight, (int)pixelMode,
                projectRelativeWidth: projectWidth, projectRelativeHeight: projectHeight,
                transparentBackground: true, disposeIntermediateFrames: true, clipLocalOutput: !canvasOutput, cancellationToken: token,
                beforeLayoutOutput: beforeLayout, allClips: allClips, keepHwAccelPicture: keepHwAccelPicture, ignoreMixture: ignoreMixture);
        }
        catch
        {
            try { frame.Dispose(); } catch { }
            throw;
        }
    }

    private static IPicture? RenderOutputPreview(RenderOutputClip marker, IReadOnlyList<IClip> allClips,
        int canvasWidth, int canvasHeight, int projectWidth, int projectHeight, uint frameIndex,
        CancellationToken token, IPicture.PicturePixelMode pixelMode)
    {
        var lower = allClips
            .Where(c => c.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip) && ClipLayerOrder.BottomToTop.Compare(c, marker) < 0)
            .ToArray();
        IPicture? lowerPicture = null;
        try
        {
            lowerPicture = Timeline.MixtureLayers(Timeline.GetFramesInOneFrame(lower, frameIndex, canvasWidth, canvasHeight,
                    pixelMode, projectWidth, projectHeight, initializeClips: false),
                frameIndex, canvasWidth, canvasHeight, pixelMode.Value,
                projectRelativeWidth: projectWidth, projectRelativeHeight: projectHeight,
                transparentBackground: true, disposeIntermediateFrames: true,
                cancellationToken: token, allClips: allClips);
            var frameMarker = ClipArgumentBinding.InitializeFrame(marker, frameIndex);
            using var clipScope = ValueProviderFrameContext.PushClip(frameMarker);
            using var frameScope = ValueProviderFrameContext.PushFrame(frameIndex,
                Math.Clamp((float)((long)frameIndex - frameMarker.StartFrame) / Math.Max(1u, frameMarker.GetEffectiveDuration()), 0f, 1f), false, token);
            var pipeline = frameMarker.MixtureInstance as ICompositionOutputPipeline;
            if (pipeline is not null && !pipeline.ShouldRender(frameMarker, frameIndex))
                return null;
            var output = pipeline is not null
                ? pipeline.ProcessCompositionInput(lowerPicture, pixelMode, canvasWidth, canvasHeight)
                : DynamicEffectGraph.CopyPicture(lowerPicture);
            return ReferenceEquals(output, lowerPicture) ? DynamicEffectGraph.CopyPicture(lowerPicture) : output;
        }
        finally
        {
            lowerPicture?.Dispose();
        }
    }

    private static int ResolveDimension(int clipDimension, int projectDimension, int canvasDimension)
        => clipDimension <= 0 || projectDimension <= 0
            ? Math.Max(1, canvasDimension)
            : Math.Max(1, (int)Math.Round((double)clipDimension * canvasDimension / projectDimension, MidpointRounding.AwayFromZero));

}
