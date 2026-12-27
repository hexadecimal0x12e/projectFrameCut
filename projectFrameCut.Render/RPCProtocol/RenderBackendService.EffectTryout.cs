using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private async ValueTask<EffectTryoutResponse> RenderEffectTryoutAsync(EffectTryoutRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Width is < 0 or > 16384 || request.Height is < 0 or > 16384)
            throw new ArgumentException("Invalid effect tryout dimensions.");
        if (request.Stage is { } stage && !Enum.IsDefined((EffectStage)stage))
            throw new ArgumentException($"Invalid effect stage '{stage}'.");
        if (request.ImplementType is { } impl && !Enum.IsDefined((EffectImplementType)impl))
            throw new ArgumentException($"Invalid effect implementation type '{impl}'.");

        BackendSession? session = request.SessionId == Guid.Empty ? null : GetSession(request.SessionId);
        using var operation = session?.BeginOperation(token);
        if (operation is not null) token = operation.Token;

        return await Task.Run(() =>
        {
            using var sources = session is null ? null : ProjectExternalSourceRuntime.Use(session.ExternalSources);
            Func<string, string>? assetResolver = session is null
                ? null
                : path => ResolveTryoutPath(session, path);

            Func<Guid, uint, int, int, IPicture>? clipFrameResolver = session is null
                ? null
                : (clipId, frameIndex, width, height) => ResolveTryoutClipFrame(session, request, clipId, frameIndex, width, height, token);

            var options = new EffectTryoutOptions
            {
                AssetPathResolver = assetResolver,
                ClipFrameResolver = clipFrameResolver,
                DefaultProjectWidth = session?.Width ?? 0,
                DefaultProjectHeight = session?.Height ?? 0,
                DefaultTotalFrames = session?.Duration ?? 0,
                FrameRate = session?.FrameRate ?? 30,
            };

            return EffectTryoutRunner.Run(request, options, token);
        }, token).ConfigureAwait(false);
    }

    private static string ResolveTryoutPath(BackendSession session, string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return rawPath;
        if (rawPath.StartsWith('$') && session.Assets.TryGetValue(rawPath[1..], out var mapped) && !string.IsNullOrWhiteSpace(mapped))
            return mapped;
        return ResolveProjectSourcePath(session.ProjectRoot, rawPath) ?? rawPath;
    }

    private IPicture ResolveTryoutClipFrame(BackendSession session, EffectTryoutRequest request, Guid clipId, uint frameIndex,
        int width, int height, CancellationToken token)
    {
        var ppb = IPicture.PicturePixelMode.Float16Picture;
        int projectWidth = Math.Max(1, request.ProjectWidth > 0 ? request.ProjectWidth : session.Width);
        int projectHeight = Math.Max(1, request.ProjectHeight > 0 ? request.ProjectHeight : session.Height);

        if (!string.IsNullOrWhiteSpace(request.TimelineJson))
        {
            var draft = JsonSerializer.Deserialize<DraftStructureJSON>(request.TimelineJson, _jsonOptions)
                ?? throw new ArgumentException("Timeline JSON is invalid.");
            if (session.CachedMedia is { } media) ApplyCachedMedia(draft, media, session.ProjectRoot);
            draft.Clips = draft.Clips.Where(c => c.Id == clipId).ToArray();
            IClip[] clips = [];
            try
            {
                clips = CreateClips(draft, session.Assets, "", session.ProjectRoot, token, null, new Dictionary<Guid, string>());
                var clip = clips.FirstOrDefault(c => c.Id == clipId)
                    ?? throw new ArgumentException($"Clip '{clipId}' was not found in the supplied timeline.");
                return ReadSingleClipSourceFrame(clip, frameIndex, width, height, projectWidth, projectHeight, ppb, token);
            }
            finally { DisposeResources(clips, [], null); }
        }

        var sessionClip = session.Clips.FirstOrDefault(c => c.Id == clipId)
            ?? throw new ArgumentException($"Clip '{clipId}' was not found in session '{session.Id}'.");
        return ReadSingleClipSourceFrame(sessionClip, frameIndex, width, height, projectWidth, projectHeight, ppb, token);
    }

    private static IPicture ReadSingleClipSourceFrame(IClip clip, uint frameIndex, int width, int height,
        int projectWidth, int projectHeight, IPicture.PicturePixelMode ppb, CancellationToken token)
    {
        uint clamped = (uint)Math.Clamp((double)frameIndex, clip.StartFrame,
            (double)clip.StartFrame + Math.Max(1u, clip.GetEffectiveDuration()) - 1);
        float progress = Math.Clamp(((float)clamped - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1);
        using var frameScope = ValueProviderFrameContext.PushFrame(clamped, progress, false, token);
        int targetW = clip.TargetWidth > 0 ? Math.Max(1, (int)Math.Round((double)clip.TargetWidth * width / projectWidth)) : width;
        int targetH = clip.TargetHeight > 0 ? Math.Max(1, (int)Math.Round((double)clip.TargetHeight * height / projectHeight)) : height;
        var frame = VideoClipRotation.ReadFrame(clip, clip.GetRelativeFrameIndex(clamped) ?? 0, targetW, targetH, ppb);
        if (frame.Width == width && frame.Height == height) return frame;
        using (frame) return EffectPictureProcessing.Resize(frame, width, height, preserveAspect: true);
    }
}
