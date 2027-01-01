using projectFrameCut.Shared;
using projectFrameCut.Drawing.Base.ReadWriteConvert;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Rendering;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private async ValueTask<RenderArtifact> RenderOutputPreviewAsync(BackendSession session, TimelineFrameRequest request,
        Guid outputId, CancellationToken token)
    {
        await session.RenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var clips = GetRenderClips(session.Clips);
            var markers = clips.OfType<RenderOutputClip>()
                .Where(c => RenderOutputClip.GetOutputId(c) == outputId)
                .OrderBy(c => c, ClipLayerOrder.BottomToTop).ToArray();
            var settings = markers.FirstOrDefault()?.Settings;
            var width = Math.Max(1, request.Width);
            var height = Math.Max(1, request.Height);
            if (settings is { FollowMainOutput: false, Width: > 0, Height: > 0 })
                height = Math.Max(1, (int)Math.Round((double)width * settings.Height / settings.Width));
            var pixelMode = IPicture.PicturePixelMode.Float16Picture;
            var visualClips = GetVisualClips(session.Clips);
            using var previewContextScope = new PreviewRenderContext(
                this, session, visualClips, request.FrameIndex, Math.Max(1, request.Width), Math.Max(1, request.Height),
                session.Width, session.Height, pixelMode, token).Enter();
            InitializePreviewClips(clips, pixelMode, request.FrameIndex, token);
            using var project = ValueProviderFrameContext.PushProject(ValueProviderFrameContext.GetTimelineFrameCount(clips));
            foreach (var marker in markers.Where(c => c.Settings.Enabled && c.IsActiveAtFrame(request.FrameIndex)))
            {
                token.ThrowIfCancellationRequested();
                using var picture = ClipPreviewRenderer.Render(marker, clips, Math.Max(1, request.Width), Math.Max(1, request.Height), session.Width, session.Height,
                    request.FrameIndex, token, pixelMode, initializeClips: false);
                if (picture is null) continue;
                using var resized = picture.Width == width && picture.Height == height
                    ? null : EffectPictureProcessing.Resize(picture, width, height, false);
                var result = resized ?? picture;
                using var downloaded = result is IHwAccelPicture gpu ? gpu.Download() : null;
                var output = downloaded ?? result;
                var relativePath = $"thumbs/unCacheablePerClip/{session.Id:N}/output_{Guid.NewGuid():N}.vfd";
                var path = _artifacts.ResolveProjectPath(session.ProjectRoot, relativePath);
                var temporary = _artifacts.CreateTemporaryPath(path);
                try
                {
                    output.SaveToDisk(temporary, PreviewVfdEncoder);
                    token.ThrowIfCancellationRequested();
                    _artifacts.CommitTemporaryFile(temporary, path);
                }
                catch
                {
                    try { File.Delete(temporary); } catch { }
                    throw;
                }
                return _artifacts.Register(session.Id, session.ProjectRoot, relativePath, "application/x-projectframecut-vfd",
                    false, true, output.Width, output.Height, session.FrameRate, PreviewPixelFormat.VfdPicture, 0, "vfd-native");
            }
            return new RenderArtifact { SessionId = session.Id, OutputInactive = true, Width = width, Height = height };
        }
        finally
        {
            session.RenderGate.Release();
        }
    }
}
