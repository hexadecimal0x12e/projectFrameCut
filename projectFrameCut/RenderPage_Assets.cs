#if !HEADLESS
using System.Globalization;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.ViewModels;

namespace projectFrameCut;

public partial class RenderPage
{
    internal RemoteProjectSession? RemoteSession { get; init; }

    private async Task RefreshRenderAssetsAsync(CancellationToken ct)
    {
        if (RemoteSession is not null) return;
        await LocalAssetLibrary.RefreshAsync(ct: ct);
        var used = ProjectAssetFile.ReferencedAssetIds(_draft);
        var assets = _projectAssets.Values.Where(a => a.RemoteSource is not null && used.Contains(a.AssetId!)).ToArray();
        var files = await RemoteAssetSources.ResolveForAssetsAsync(assets, ct);
        foreach (var asset in assets) _projectAssets[asset.AssetId!] = asset with { Path = files[asset.RemoteSource!] };
    }

    private async Task<RenderSession> OpenRemoteRenderAsync(RemoteProjectSession remote, Guid sessionId, CancellationToken ct)
    {
        var revision = await remote.Editing.GetRevisionAsync(ct);
        return await remote.Client.OpenProjectAsync(new()
        {
            SessionId = sessionId, ProjectRoot = remote.LocalRenderRoot ?? remote.ProjectRoot,
            CacheRoot = remote.LocalRenderRoot ?? string.Empty, EditingSessionId = revision.SessionId,
            EditingRevision = revision.Revision
        }, ct);
    }

    private async Task RenderProjectViaSessionAsync(RemoteProjectSession remote, RenderPageViewModel options, string resultPath,
        string encoder, string pixelFormat, bool includeAudio, IReadOnlyList<RenderOutputRequest>? outputs, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        RenderJob? job = null;
        try
        {
            await OpenRemoteRenderAsync(remote, id, ct);
            SetSubProg("Render");
            job = await remote.Client.RenderProjectAsync(new()
            {
                SessionId = id, Width = int.Parse(options.Width), Height = int.Parse(options.Height),
                FrameRate = Math.Max(1, (int)Math.Round(double.Parse(options.Framerate, CultureInfo.InvariantCulture))),
                Encoder = encoder, PixelFormat = pixelFormat, IncludeAudio = includeAudio,
                OutputFileName = Path.GetFileName(resultPath),
                PreserveAlpha = remote.LocalRenderRoot is not null && options.PreserveAlpha,
                PreserveHdrBrightness = remote.LocalRenderRoot is not null && options.PreserveHdrBrightness,
                ReuseDynamicPreviewCache = remote.LocalRenderRoot is not null && SettingsManager.IsBoolSettingTrue("render_reuseDynamicPreviewCache"),
                MaxParallelWorkers = _renderSchedulingOptions.MaxParallelWorkers,
                Outputs = outputs?.ToList() ?? [],
            }, ct);
            while (job.State is RenderJobState.Queued or RenderJobState.Running)
            {
                await ApplyRenderJobStatusAsync(job);
                await Task.Delay(500, ct);
                job = await remote.Client.GetJobStatusAsync(job.JobId, ct);
            }
            await ApplyRenderJobStatusAsync(job);
            if (job.State == RenderJobState.Canceled) throw new OperationCanceledException(ct);
            if (job.State != RenderJobState.Completed || job.Artifact is not { } artifact)
            {
                job.Error?.ThrowAsException();
                throw new InvalidOperationException($"Render job ended in state {job.State}.");
            }
            await CopyRenderArtifactAsync(remote, artifact, resultPath, ct);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (job?.State is RenderJobState.Queued or RenderJobState.Running)
                    await remote.Client.CancelJobAsync(job.JobId, cleanup.Token);
                await remote.Client.CloseProjectAsync(id, cleanup.Token);
            }
            catch (Exception ex) { Log(ex, "Close remote export session", this); }
        }
    }

    private async Task CopyRenderArtifactAsync(RemoteProjectSession remote, RenderArtifact artifact, string path, CancellationToken ct)
    {
        var source = await remote.MaterializeArtifactAsync(artifact, remote.GetArtifactCacheRoot(_project.ProjectUniqueId), ct);
        await Task.Run(() => File.Copy(source, path, overwrite: true), ct);
    }
}
#endif
