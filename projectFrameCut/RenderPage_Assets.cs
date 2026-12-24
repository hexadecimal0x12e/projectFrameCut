#if !HEADLESS
using System.Globalization;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
using projectFrameCut.ViewModels;

namespace projectFrameCut;

public partial class RenderPage
{
    internal RemoteProjectSession? RemoteSession { get; set; }
    /// <summary>True when this page owns its remote session and may reopen it in local-render mode.</summary>
    internal bool CanSwitchRenderMode { get; init; }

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
            CacheRoot = remote.LocalRenderRoot is { } root ? ProjectCachePaths.GetRoot(root) : string.Empty,
            EditingSessionId = revision.SessionId,
            EditingRevision = revision.Revision,
            AllowedExternalSources = remote.GetExternalSourceApprovals(),
        }, ct);
    }

    /// <summary>
    /// Renders through an open project session. <paramref name="keepOnServer"/> keeps the produced
    /// artifact on the server instead of downloading it into <paramref name="resultPath"/>.
    /// </summary>
    private async Task<RenderArtifact?> RenderProjectViaSessionAsync(RemoteProjectSession remote, RenderPageViewModel options,
        string outputFileName, string? resultPath, string encoder, string pixelFormat, bool includeAudio,
        IReadOnlyList<RenderOutputRequest>? outputs, bool keepOnServer, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        RenderJob? job = null;
        string? localPreviewPath = null;
        long lastPreviewVersion = 0;
        if (remote.LocalRenderRoot is not null)
        {
            localPreviewPath = Path.Combine(RenderCacheDirectory, $"render-preview-{Guid.NewGuid():N}");
            _activeCliPreviewPath = localPreviewPath;
            _activeCliPreviewStateToken = null;
        }
        try
        {
            await OpenRemoteRenderAsync(remote, id, ct);
            SetSubProg("Render");
            job = await remote.Client.RenderProjectAsync(new()
            {
                SessionId = id, Width = int.Parse(options.Width), Height = int.Parse(options.Height),
                FrameRate = Math.Max(1, (int)Math.Round(double.Parse(options.Framerate, CultureInfo.InvariantCulture))),
                Encoder = encoder, PixelFormat = pixelFormat, IncludeAudio = includeAudio,
                OutputFileName = outputFileName,
                PreserveAlpha = remote.LocalRenderRoot is not null && options.PreserveAlpha,
                PreserveHdrBrightness = remote.LocalRenderRoot is not null && options.PreserveHdrBrightness,
                ReuseDynamicPreviewCache = remote.LocalRenderRoot is not null && SettingsManager.IsBoolSettingTrue("render_reuseDynamicPreviewCache"),
                MaxParallelWorkers = _renderSchedulingOptions.MaxParallelWorkers,
                Outputs = outputs?.ToList() ?? [],
                EnablePreview = true,
                PreviewPath = localPreviewPath ?? string.Empty,
            }, ct);
            while (job.State is RenderJobState.Queued or RenderJobState.Running)
            {
                await ApplyRenderJobStatusAsync(job);
                if (localPreviewPath is not null)
                    await RefreshCliPreviewAsync();
                else if (job.PreviewVersion > lastPreviewVersion && job.PreviewPng is { Length: > 0 } png)
                {
                    lastPreviewVersion = job.PreviewVersion;
                    await Dispatcher.DispatchAsync(() =>
                        PreviewImage.Source = ImageSource.FromStream(() => new MemoryStream(png)));
                }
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
            if (keepOnServer)
            {
                Log($"Render completed on the remote server. Artifact: '{Path.Combine(remote.ProjectRoot, artifact.ProjectRelativePath)}'.");
                return artifact;
            }
            if (resultPath is null) throw new InvalidOperationException("A local render result path is required.");
            await CopyRenderArtifactAsync(remote, artifact, resultPath, ct);
            return artifact;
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
            if (localPreviewPath is not null)
            {
                foreach (var previewFile in new[]
                {
                    VideoBuilder.GetPreviewStatePath(localPreviewPath),
                    VideoBuilder.GetPreviewSlotPath(localPreviewPath, 'A'),
                    VideoBuilder.GetPreviewSlotPath(localPreviewPath, 'B'),
                    VideoBuilder.GetPreviewSlotPath(localPreviewPath, 'A') + ".tmp",
                    VideoBuilder.GetPreviewSlotPath(localPreviewPath, 'B') + ".tmp",
                    VideoBuilder.GetPreviewStatePath(localPreviewPath) + ".tmp"
                })
                {
                    try { File.Delete(previewFile); } catch { }
                }
                if (_activeCliPreviewPath == localPreviewPath) _activeCliPreviewPath = null;
            }
        }
    }

    private async Task CopyRenderArtifactAsync(RemoteProjectSession remote, RenderArtifact artifact, string path, CancellationToken ct)
    {
        var source = await remote.MaterializeArtifactAsync(artifact, remote.GetArtifactCacheRoot(_project.ProjectUniqueId), ct);
        await Task.Run(() => File.Copy(source, path, overwrite: true), ct);
    }
}
#endif
