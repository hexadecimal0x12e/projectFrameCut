#if !HEADLESS
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut;

public partial class RenderPage
{
    private const string RenderTargetSettingKey = "render_RemoteRenderTarget";

    private enum RenderTargetKind { Local, CurrentServer, RemoteServer }

    private sealed record RenderTargetOption(string Label, RemoteSource? Source, RenderTargetKind Kind);

    private readonly List<RenderTargetOption> _renderTargetOptions = [];
    private RemoteSource? _remoteRenderTarget;
    private RenderTargetKind _renderTargetKind = RenderTargetKind.Local;

    /// <summary>True for a project opened from a remote server rather than this machine's local daemon.</summary>
    private bool IsRemoteServerProject => _isRemoteProject && RemoteSession is { IsLocalDaemon: false };

    /// <summary>
    /// Lists the render targets. Local projects offer this machine plus every configured server
    /// that advertises remote rendering; remote projects offer their own server (no upload) plus
    /// other remote render servers (the project is packaged from the source server first).
    /// Manifests are cached locally, so they are refreshed in the background.
    /// </summary>
    private async Task InitializeRenderTargetsAsync()
    {
        if (!MauiProgram.ShowRemoteSources) return;
        try
        {
            var sources = RemoteSources.Read();
            BuildRenderTargets(sources);
            var refreshed = await Task.WhenAll(sources.Select(async source =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try { return await RemoteSources.RefreshAsync(source, timeout.Token); }
                catch (Exception ex) { Log(ex, $"Refresh remote source '{source.Name}'"); return false; }
            }));
            if (refreshed.Any(changed => changed) && !running) BuildRenderTargets(RemoteSources.Read());
        }
        catch (Exception ex) { Log(ex, "Initialize render targets", this); }
    }

    private void BuildRenderTargets(List<RemoteSource> sources)
    {
        var options = new List<RenderTargetOption>();
        if (IsRemoteServerProject && RemoteSession is { } session)
        {
            bool canSwitch = session.LocalRenderRoot is not null
                || (CanSwitchRenderMode && session.ServerId is not null && session.Connection is not null
                    && !string.IsNullOrEmpty(session.ProjectId));
            if (canSwitch) options.Add(new(Localized.RenderPage_RenderTarget_Local, null, RenderTargetKind.Local));
            var server = string.IsNullOrWhiteSpace(session.ServerName) ? Localized.RenderPage_RenderTarget_CurrentServer : session.ServerName;
            options.Add(new($"{server} ({Localized.RenderPage_RenderTarget_CurrentServer})", null, RenderTargetKind.CurrentServer));
            // Servers without a discovered manifest (legacy single-project sessions) cannot package the project.
            if (session.ServerId is not null && session.ServerName is not null)
                options.AddRange(sources.Where(source => source.Manifest?.RemoteRender == true && source.ServerId != session.ServerId)
                    .Select(source => new RenderTargetOption(LabelOf(source, sources), source, RenderTargetKind.RemoteServer)));
        }
        else
        {
            options.Add(new(Localized.RenderPage_RenderTarget_Local, null, RenderTargetKind.Local));
            options.AddRange(sources.Where(source => source.Manifest?.RemoteRender == true)
                .Select(source => new RenderTargetOption(LabelOf(source, sources), source, RenderTargetKind.RemoteServer)));
            if (options.Count <= 1)
            {
                _renderTargetOptions.Clear();
                RenderTargetPicker.IsVisible = false;
                _remoteRenderTarget = null;
                _renderTargetKind = RenderTargetKind.Local;
                return;
            }
        }

        // Remote projects always default to their own server; local projects remember the last pick.
        string selected = IsRemoteServerProject ? string.Empty : SettingsManager.GetSetting(RenderTargetSettingKey, "");
        int index = IsRemoteServerProject
            ? options.FindIndex(option => option.Kind == RenderTargetKind.CurrentServer)
            : selected.Length == 0 ? 0 : options.FindIndex(option => option.Source is { } source && source.Id.ToString("N") == selected);
        if (index < 0) index = 0;
        _renderTargetOptions.Clear();
        _renderTargetOptions.AddRange(options);
        RenderTargetPicker.ItemsSource = options.Select(option => option.Label).ToArray();
        RenderTargetPicker.SelectedIndex = index;
        RenderTargetPicker.IsVisible = true;
        ApplyRenderTarget(index);
    }

    private static string LabelOf(RemoteSource source, List<RemoteSource> sources)
        => sources.Count(other => string.Equals(other.Name, source.Name, StringComparison.CurrentCultureIgnoreCase)) > 1
            ? $"{source.Name} ({source.Server.Authority})" : source.Name;

    private void RenderTargetPicker_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (RenderTargetPicker.SelectedIndex < 0 || RenderTargetPicker.SelectedIndex >= _renderTargetOptions.Count) return;
        ApplyRenderTarget(RenderTargetPicker.SelectedIndex);
        if (!IsRemoteServerProject)
            SettingsManager.WriteSetting(RenderTargetSettingKey, _remoteRenderTarget?.Id.ToString("N") ?? "");
    }

    private void ApplyRenderTarget(int index)
    {
        var option = _renderTargetOptions[index];
        _remoteRenderTarget = option.Source;
        _renderTargetKind = option.Kind;
        if (option.Source is { } chosen) Log($"Render target: '{chosen.Name}'.");
    }

    /// <summary>
    /// Reopens the remote project session in the mode the selected target requires: split
    /// (local rendering) when rendering on this machine, normal when rendering on a server.
    /// </summary>
    private async Task ApplyRemoteRenderModeAsync(CancellationToken ct)
    {
        if (!IsRemoteServerProject || RemoteSession is not { } session) return;
        bool local = _renderTargetKind == RenderTargetKind.Local;
        if (local == (session.LocalRenderRoot is not null)) return;
        if (session.Connection is not { } connection || string.IsNullOrEmpty(session.ProjectId))
            throw new NotSupportedException(local
                ? "This project session cannot render on the local machine."
                : "This project session cannot render on the server.");
        var projectId = session.ProjectId;
        SetSubProg("Init");
        Log(local
            ? $"Switching the remote project to local rendering (project {projectId})."
            : $"Switching the remote project back to server rendering (project {projectId}).");
        var approvals = session.GetExternalSourceApprovals();
        var selectionInitialized = session.HasExternalSourceSelection;
        RemoteSession = null;
        await session.CloseAsync();
        var replacement = await RemoteProjectSession.OpenManagedAsync(connection, projectId, ct, splitRendering: local);
        replacement.SetExternalSourceApprovals(approvals);
        replacement.SetExternalSourceSelectionInitialized(selectionInitialized);
        RemoteSession = replacement;
    }

    /// <summary>Packages the project and renders it on the selected server.</summary>
    private async Task<RenderArtifact?> RenderProjectOnRemoteTargetAsync(RemoteSource target, RenderPageViewModel vm, string encoder,
        string extension, string pixelFormat, IReadOnlyList<RenderOutputRequest> outputs, CancellationToken ct,
        RemoteProjectSession? sourceSession = null)
    {
        var connection = await RemoteSources.ConnectAsync(target, ct);
        if (connection.Manifest?.RemoteRender != true)
            throw new InvalidOperationException(Localized.RenderPage_RemoteRender_Unsupported(target.Name));
        if (!await DisplayAlertAsync(Localized.RenderPage_RenderTarget,
                Localized.RenderPage_RemoteRender_Confirm(target.Name), Localized._Confirm, Localized._Cancel)) return null;

        string? mirror = null;
        string? package = null;
        RemoteProjectSession? session = null;
        try
        {
            if (vm.UseAlphaBrightnessPackage)
                Log("Alpha/Brightness packaging is not supported for remote render targets; the server renders a regular video.", "warn");
            SetSubProg("PackProject");
            if (sourceSession is not null && !sourceSession.IsLocalDaemon)
            {
                mirror = Path.Combine(MauiProgram.CachePath, "RemoteRenderMirror", Guid.NewGuid().ToString("N"));
                await sourceSession.MaterializeProjectAsync(mirror,
                    (done, total) => ReportRemoteProgress(Localized.RenderPage_SubProg_PackProject, done, total), ct);
                package = await RemoteRenderPackage.BuildAsync(mirror, _projectAssets,
                    (done, total) => ReportRemoteProgress(Localized.RenderPage_SubProg_PackProject, done, total), ct);
            }
            else
            {
                string root = sourceSession?.ProjectRoot ?? _workingPath;
                package = await RemoteRenderPackage.BuildAsync(root, _projectAssets,
                    (done, total) => ReportRemoteProgress(Localized.RenderPage_SubProg_PackProject, done, total), ct);
            }
            SetSubProg("UploadProject");
            session = await RemoteProjectSession.OpenRenderUploadAsync(connection, package,
                new Progress<(long Sent, long Total)>(p => ReportRemoteProgress(Localized.RenderPage_SubProg_UploadProject, p.Sent, p.Total)), ct);
            var capabilities = await session.Client.GetCapabilitiesAsync(ct);
            if (!capabilities.Encoders.Contains(encoder, StringComparer.OrdinalIgnoreCase))
            {
                Log($"Encoder '{encoder}' is not available on '{target.Name}'. Falling back to 'libx264'.", "warn");
                encoder = "libx264";
            }
            Log($"Rendering project on '{target.Name}' with encoder '{encoder}'.");
            var fileName = $"{RenderOutputSettings.SafeFileName(_project.ProjectName ?? "project")}_{DateTime.Now:yyyyMMdd_HHmmss}{extension}";
            var artifact = await RenderProjectViaSessionAsync(session, vm, fileName, null, encoder, pixelFormat, includeAudio: true,
                outputs, keepOnServer: true, ct);
            if (artifact is { } produced)
            {
                var path = Path.Combine(session.ProjectRoot, produced.ProjectRelativePath);
                Log($"Remote render completed on '{target.Name}': '{path}'.");
                await DisplayAlertAsync(Localized.RenderPage_RenderTarget,
                    Localized.RenderPage_RemoteRender_Completed(target.Name, path), Localized._OK);
            }
            return artifact;
        }
        catch (Exception ex) when (ex is RemoteRenderPackageException or RemoteProjectMediaException)
        {
            IReadOnlyList<string> missing = ex switch
            {
                RemoteRenderPackageException packageError => packageError.MissingFiles,
                RemoteProjectMediaException mediaError => mediaError.MissingAssets,
                _ => [],
            };
            throw new InvalidDataException(Localized.RenderPage_RemoteRender_MissingFiles(missing.Count,
                string.Join(Environment.NewLine, missing.Take(5))), ex);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.CloseAsync(); }
                catch (Exception ex) { Log(ex, "Close remote render session", this); }
            }
            if (package is not null) RemoteRenderPackage.Delete(package);
            if (mirror is not null)
            {
                try { if (Directory.Exists(mirror)) Directory.Delete(mirror, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex, "Clean remote project mirror", this); }
            }
        }
    }

    private void ReportRemoteProgress(string stage, long done, long total)
    {
        if (total <= 0) return;
        double value = Math.Clamp((double)done / total, 0, 1);
        Dispatcher.Dispatch(() =>
        {
            SubProgress.Progress = value;
            SubProgLabel.Text = $"{stage} ({done:N0}/{total:N0}, {value:P1})";
        });
    }
}
#endif
