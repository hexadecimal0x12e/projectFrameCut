using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.Rendering;

internal static class FrameComposition
{
    public static IPicture Compose(IEnumerable<RenderClipContent?> clips, uint frameIndex, RenderComposerOptions options, IPicture blankFrame,
        CancellationToken token, bool clipLocalOutput = false, bool keepHwAccelPicture = false)
    {
        var active = clips.Where(clip => clip is not null).Select(clip => (Clip: clip!.Clip, Content: clip)).ToArray();
        return ComposeCore(active, frameIndex, options, blankFrame, token, clipLocalOutput, keepHwAccelPicture);
    }

    internal static IPicture Compose(IReadOnlyList<IClip> activeClips, IReadOnlyDictionary<Guid, RenderClipContent?> contents,
        uint frameIndex, RenderComposerOptions options, IPicture blankFrame, CancellationToken token)
    {
        var active = activeClips.Select(clip => (Clip: clip, Content: contents.GetValueOrDefault(clip.Id))).ToArray();
        return ComposeCore(active, frameIndex, options, blankFrame, token, clipLocalOutput: false, keepHwAccelPicture: false);
    }

    private static IPicture ComposeCore(IReadOnlyList<(IClip Clip, RenderClipContent? Content)> activeClips, uint frameIndex,
        RenderComposerOptions options, IPicture blankFrame, CancellationToken token, bool clipLocalOutput, bool keepHwAccelPicture)
    {
        using var diagnostic = RenderFrameDiagnostics.Current?.Measure("Compositing");
        var temporary = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        IPicture? result = null, output = null;
        IPicture Track(IPicture picture) { temporary.Add(picture); return picture; }
        void Release(IPicture picture)
        {
            temporary.Remove(picture);
            picture.Dispose();
        }
        IPicture Replace(IPicture source, IPicture picture)
        {
            Track(picture);
            if (!ReferenceEquals(source, picture)) Release(source);
            return picture;
        }
        var pendingLayers = new List<MixtureLayer>();
        var pendingClips = new List<IClip>();
        IMixture? batchMixture = null;

        void FlushBatch()
        {
            if (pendingLayers.Count == 0) return;
            var activeMixture = batchMixture ?? ClassicOverlayMixture.Default;
            using var blendTiming = RenderFrameDiagnostics.Current?.Measure($"Blend ({activeMixture.GetType().Name}, {pendingLayers.Count} layers)");
            IPicture? baseInput = result;
            if (baseInput is null && PreviewRenderComposer.RequiresBackdrop(pendingClips[0]))
                baseInput = blankFrame;
            var mixed = Track(EffectPictureProcessing.Mix(activeMixture, baseInput, pendingLayers,
                IPicture.PicturePixelMode.Float16Picture, options.TargetWidth, options.TargetHeight));
            if (result is not null && !ReferenceEquals(result, mixed)) Release(result);
            for (int i = 0; i < pendingLayers.Count; i++)
            {
                var lp = pendingLayers[i].Picture;
                if (!ReferenceEquals(lp, mixed)) Release(lp);
            }
            for (int i = 0; i < pendingClips.Count; i++)
                pendingClips[i].EffectStagePlan?.Complete(pendingClips[i], EffectStage.Composition, frameIndex);
            result = mixed;
            pendingLayers.Clear();
            pendingClips.Clear();
            batchMixture = null;
        }

        try
        {
            foreach (var (activeClip, content) in activeClips)
            {
                token.ThrowIfCancellationRequested();
                if (activeClip is RenderOutputClip marker)
                {
                    if (options.RenderOutputs is { } outputs && outputs.Contains(marker.Id))
                    {
                        FlushBatch();
                        var lower = result ?? blankFrame;
                        outputs.Capture(marker, frameIndex, lower, token);
                    }
                    continue;
                }
                if (content is null) continue;
                using var endpointClip = ClipValueFrameContext.Current?.EnterClip(content.Clip.Id, independent: true);
                using var clipScope = ValueProviderFrameContext.PushClip(content.Clip);
                using var frameScope = ValueProviderFrameContext.PushFrame(frameIndex,
                    Math.Clamp(((float)frameIndex - content.Clip.StartFrame) / Math.Max(1u, content.Clip.GetEffectiveDuration()), 0, 1), false, token);
                using var clipTiming = RenderFrameDiagnostics.Current?.Measure($"Compose clip {content.Clip.Name} ({content.Clip.Id})", "Compose clip");
                IPicture frame;
                using (RenderFrameDiagnostics.Current?.Measure("Copy picture"))
                    frame = Track(DynamicEffectGraph.CopyPicture(content.Picture));

                if (clipLocalOutput && !content.IsCanvas)
                {
                    FlushBatch();
                    frame = Replace(frame, EffectRuntimeDefaults.ApplyOpacity(frame, content.Position.Opacity));
                    using var layoutTiming = RenderFrameDiagnostics.Current?.Measure("Layout, resize and rotation");
                    var pos = content.Position;
                    if (pos.TargetWidth > 0 && pos.TargetHeight > 0 && (frame.Width != pos.TargetWidth || frame.Height != pos.TargetHeight))
                        frame = Replace(frame, Resize(frame, pos.TargetWidth, pos.TargetHeight, content.PreserveAspect));
                    frame = Replace(frame, VideoClipRotation.Rotate(frame, pos.Rotation));
                    output = keepHwAccelPicture ? frame : EffectPictureProcessing.Materialize(frame);
                    return output;
                }

                var posEff = content.Position;
                ClipPositionTuple layerPos;
                if (content.IsCanvas)
                {
                    layerPos = new ClipPositionTuple(0, 0, frame.Width, frame.Height, false, 0, posEff.Opacity);
                }
                else
                {
                    int targetW = posEff.TargetWidth > 0 ? posEff.TargetWidth : frame.Width;
                    int targetH = posEff.TargetHeight > 0 ? posEff.TargetHeight : frame.Height;
                    if (content.PreserveAspect && posEff.TargetWidth > 0 && posEff.TargetHeight > 0)
                    {
                        if ((double)frame.Width / frame.Height > (double)targetW / targetH)
                            targetH = Math.Max(1, (int)Math.Round((double)targetW * frame.Height / frame.Width, MidpointRounding.AwayFromZero));
                        else
                            targetW = Math.Max(1, (int)Math.Round((double)targetH * frame.Width / frame.Height, MidpointRounding.AwayFromZero));
                    }
                    int x = ScaleCoordinateToTarget(posEff.TargetX, options.ProjectRelativeWidth, options.TargetWidth);
                    int y = ScaleCoordinateToTarget(posEff.TargetY, options.ProjectRelativeHeight, options.TargetHeight);
                    if (options.AutoCenterImplicitClip && (content.CenterImplicit ?? ShouldAutoCenterImplicitClip(content.Clip)) && y == 0 && targetH < options.TargetHeight)
                        y += (options.TargetHeight - targetH) / 2;
                    // Align rotation center to the original posEff target box when resized/rotated.
                    if (posEff.TargetWidth > 0 && posEff.TargetHeight > 0 && (targetW != posEff.TargetWidth || targetH != posEff.TargetHeight))
                    {
                        x += (int)Math.Round((posEff.TargetWidth - targetW) / 2d);
                        y += (int)Math.Round((posEff.TargetHeight - targetH) / 2d);
                    }
                    layerPos = new ClipPositionTuple(x, y, targetW, targetH, false, posEff.Rotation, posEff.Opacity);
                }

                var clipMixture = content.Clip.MixtureInstance ?? ClassicOverlayMixture.Default;
                if (pendingLayers.Count > 0 && !ReferenceEquals(batchMixture, clipMixture))
                {
                    FlushBatch();
                }
                batchMixture = clipMixture;
                pendingLayers.Add(new MixtureLayer(frame, layerPos, content.PreserveAspect));
                pendingClips.Add(content.Clip);
            }
            FlushBatch();
            if (result is not null && (result.Width != options.TargetWidth || result.Height != options.TargetHeight))
            {
                using var resizeTiming = RenderFrameDiagnostics.Current?.Measure("Resize output");
                result = Replace(result, Resize(result, options.TargetWidth, options.TargetHeight, false));
            }
            using (RenderFrameDiagnostics.Current?.Measure("Materialize output / GPU readback"))
                output = keepHwAccelPicture ? result ?? EffectPictureProcessing.Copy(blankFrame)
                    : EffectPictureProcessing.Materialize(result ?? EffectPictureProcessing.Copy(blankFrame));
            return output;
        }
        finally
        {
            foreach (var frame in temporary)
                if (!ReferenceEquals(frame, output)) frame.Dispose();
        }
    }

    private static IPicture Resize(IPicture frame, int width, int height, bool preserveAspect)
        => EffectPictureProcessing.Resize(frame, width, height, preserveAspect);

    internal static int ScaleCoordinateToTarget(int value, int relativeValue, int targetValue)
    {
        if (value == 0)
        {
            return 0;
        }

        if (relativeValue > 0 && targetValue > 0 && relativeValue != targetValue)
        {
            return (int)Math.Round((double)value * targetValue / relativeValue, MidpointRounding.AwayFromZero);
        }

        return value;
    }

    internal static bool ShouldAutoCenterImplicitClip(IClip clip)
    {
        if (HasExplicitTargetRect(clip))
        {
            return false;
        }

        return !HasLegacyInternalPlaceResizeEffects(clip);
    }

    internal static bool HasExplicitTargetRect(IClip clip)
        => clip.TargetX != 0 || clip.TargetY != 0 || clip.TargetWidth > 0 || clip.TargetHeight > 0;

    private static bool HasLegacyInternalPlaceResizeEffects(IClip clip)
    {
        if (clip.Effects is null || clip.Effects.Length == 0)
        {
            return false;
        }

        return clip.Effects.Any(effect => effect is not null
            && (string.Equals(effect.Name, "__Internal_Place__", StringComparison.Ordinal)
                || string.Equals(effect.Name, "__Internal_Resize__", StringComparison.Ordinal)
                || (string.IsNullOrWhiteSpace(effect.Name)
                    && (string.Equals(effect.TypeName, "Place", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(effect.TypeName, "Resize", StringComparison.OrdinalIgnoreCase)))));
    }
}
