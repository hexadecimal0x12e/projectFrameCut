using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.LivePreview;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
#if WINDOWS
using Microsoft.Graphics.Canvas;
using DirectXPixelFormat = Windows.Graphics.DirectX.DirectXPixelFormat;
#endif

namespace projectFrameCut.InteractableEditor;

public sealed partial class DynamicPreview
{
#if WINDOWS
    private int _hdrCompositionErrorLogged;
#endif

    private void ComposeTransparentHdrPreviews(PreparedPreview[] previews, int width, int height,
        int projectWidth, int projectHeight, uint frameIndex, CancellationToken token)
    {
#if WINDOWS
        try
        {
            var layers = new List<(PreparedPreview Preview, int Index, PreviewFrameSource Frame, Rect Bounds)>();
            for (int i = 0; i < previews.Length; i++)
            {
                var p = previews[i];
                if (p.Source is null || !ClipArgumentBinding.ShouldRender(p.Source)
                    || !_previewFrames.TryGetValue(p, out var f) || f.ScRgb is null) continue;
                var rect = GetPreviewCompositionRect(p, width, height, projectWidth, projectHeight, frameIndex);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                double scale = Math.Min(rect.Width / f.Width, rect.Height / f.Height);
                layers.Add((p, i, f, new(rect.X + (rect.Width - f.Width * scale) / 2,
                    rect.Y + (rect.Height - f.Height * scale) / 2, f.Width * scale, f.Height * scale)));
            }
            layers.Sort((a, b) => ClipLayerOrder.BottomToTop.Compare(a.Preview.Source!, b.Preview.Source!));
            for (int top = layers.Count - 1; top >= 0; top--)
            {
                token.ThrowIfCancellationRequested();
                var preview = layers[top].Preview;
                var source = layers[top].Frame;
                if (source.ScRgb is not { HasTransparency: true }) continue;

                int bottom = top - 1;
                for (; bottom >= 0; bottom--)
                {
                    var rect = layers[bottom].Bounds;
                    // An opaque local image can still leave part of the canvas uncovered.
                    if (layers[bottom].Frame.ScRgb is { HasTransparency: false } && rect.Left <= 0 && rect.Top <= 0
                        && rect.Right >= width && rect.Bottom >= height) break;
                }
                bottom = Math.Max(0, bottom);
                using var target = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(), width, height, 96,
                    DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                using (var drawing = target.CreateDrawingSession())
                {
                    drawing.Clear(Microsoft.UI.Colors.Black);
                    for (int i = bottom; i <= top; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var pixels = layers[i].Frame.ScRgb!;
                        lock (pixels.PixelsGate)
                        {
                            if (!pixels.IsCurrent) throw new OperationCanceledException("The preview buffer was replaced.", token);
                            using var bitmap = CanvasBitmap.CreateFromBytes(target, pixels.Bytes, pixels.Width, pixels.Height,
                                DirectXPixelFormat.R16G16B16A16Float, 96, CanvasAlphaMode.Premultiplied);
                            var rect = layers[i].Bounds;
                            drawing.DrawImage(bitmap, new global::Windows.Foundation.Rect(rect.X, rect.Y, rect.Width, rect.Height));
                        }
                    }
                }
                var frame = new PreviewFrameSource("", width, height, PreviewPixelFormat.Rgba16FloatScRgb, true)
                {
                    IsSdrProject = source.IsSdrProject,
                    ScRgb = new(target.GetPixelBytes(), width, height, checked(width * 8), false),
                };
                var merged = CreatePreparedClipPreview(preview.Source!, frame, positioned: true);
                previews[layers[top].Index] = new PreparedPreview(merged.ClipId, merged.ViewFactory, null, merged.Source,
                    isPositionedClipPreview: true, isTransparentAt: preview.IsTransparentAt);
                for (int i = bottom; i < top; i++)
                {
                    var p = layers[i].Preview;
                    previews[layers[i].Index] = new PreparedPreview(p.ClipId, () => new ContentView(), null, p.Source,
                        isPositionedClipPreview: p.IsPositionedClipPreview, isTransparentAt: p.IsTransparentAt);
                }
                top = bottom;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _hdrCompositionErrorLogged, 1) == 0)
                Log(ex, "Compose transparent HDR preview layers", this);
        }
#endif
    }

#if WINDOWS
    private static Rect GetPreviewCompositionRect(PreparedPreview preview, int width, int height,
        int projectWidth, int projectHeight, uint frame)
    {
        if (preview.IsPositionedClipPreview || preview.IsCanvasPreview) return new(0, 0, width, height);
        var clip = preview.Source!;
        double x = clip.TargetX, y = clip.TargetY;
        double w = clip.TargetWidth > 0 ? clip.TargetWidth : projectWidth;
        double h = clip.TargetHeight > 0 ? clip.TargetHeight : projectHeight;
        float rotation = clip.Rotation;
        foreach (var effect in (clip.EffectsInstances ?? []).Where(e => e.Enabled).OrderBy(e => e.Index))
        {
            ClipPositionTuple pos;
            if (effect is IContinuousClipPositionProvider continuous) pos = continuous.GetPosition(clip, frame, projectWidth, projectHeight);
            else if (effect is IClipPositionProvider provider) pos = provider.GetPosition(clip, projectWidth, projectHeight);
            else continue;
            if (pos.IsDelta)
            {
                x += pos.TargetX;
                y += pos.TargetY;
                w += pos.TargetWidth;
                h += pos.TargetHeight;
                rotation += pos.Rotation;
            }
            else
            {
                x = pos.TargetX;
                y = pos.TargetY;
                if (pos.TargetWidth > 0) w = pos.TargetWidth;
                if (pos.TargetHeight > 0) h = pos.TargetHeight;
                rotation = pos.Rotation;
            }
        }
        (x, y, w, h) = VideoClipRotation.GetBounds(rotation, x, y, w, h);
        return new(x * width / projectWidth, y * height / projectHeight, w * width / projectWidth, h * height / projectHeight);
    }
#endif
}
