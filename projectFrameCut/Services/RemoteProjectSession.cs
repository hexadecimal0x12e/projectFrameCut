using projectFrameCut.Editing;
using System.Text.Json;
using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

/// <summary>
/// Owns a remote projectFrameCut session. Project state (open/save/history)
/// travels through the editing RPC endpoint, while previews and renders use the
/// render RPC endpoint.
/// </summary>
internal sealed class RemoteProjectSession : IAsyncDisposable
{
    private readonly EditingClient _editing;
    private IRenderClient _render;
    private readonly Func<RenderArtifact, string, CancellationToken, Task<string>> _artifactResolver;
    private Guid? _serverId;
    private int _closed;
    private ProjectManagementClient? _lease;
    private CancellationTokenSource? _leaseLifetime;
    private Task? _heartbeat;
    private RemoteRenderStateRelay? _renderStateRelay;
    private RenderServerProcessManager? _localRenderer;
    private readonly SemaphoreSlim _rendererGate = new(1, 1);

    private RemoteProjectSession(
        EditingClient editing,
        IRenderClient render,
        EditingProjectState state,
        Func<RenderArtifact, string, CancellationToken, Task<string>> artifactResolver)
    {
        _editing = editing;
        _render = render;
        _artifactResolver = artifactResolver;
        State = state;
    }

    public EditingClient Editing => _editing;
    public IRenderClient Client => Volatile.Read(ref _render);
    public EditingProjectState State { get; private set; }
    public EditingRevision Revision => State.Version;
    public string ProjectRoot => State.ProjectRoot;
    public ProjectJSONStructure Project => Deserialize<ProjectJSONStructure>(State.ProjectJson);
    public DraftStructureJSON Draft => Deserialize<DraftStructureJSON>(State.TimelineJson);
    public List<AssetItem> Assets => Deserialize<List<AssetItem>>(State.AssetsJson);
    internal RemoteAssetEndpoint GlobalAssetEndpoint { get; private set; } = null!;
    internal RemoteAssetEndpoint? ProjectAssetEndpoint { get; private set; }
    internal Guid CacheServerId { get; private init; }
    internal string? LocalRenderRoot { get; private init; }
    internal Task? LocalRendererExit => Volatile.Read(ref _localRenderer)?.WorkerExitTask;
    internal IReadOnlyDictionary<string, string>? CachedSources => _renderStateRelay?.CachedSources;
    internal string? FindCachedSource(string? source) => source is null ? null : CachedSources?.GetValueOrDefault(source);

    public static async Task<RemoteProjectSession> OpenManagedAsync(RemoteServerConnection server, string projectId, CancellationToken ct,
        bool splitRendering = false)
    {
        var serverId = server.Manifest?.ServerId;
        var clientId = $"remote-editor-{Guid.NewGuid():N}";
        await using var manager = new ProjectManagementClient(server.Connect("projects", clientId));
        var info = await manager.SendAsync<ManagedProjectSessionInfo>(splitRendering ? ProjectManagementOperation.OpenEditingSession : ProjectManagementOperation.OpenProjectSession,
            new() { ProjectId = projectId }, ct).ConfigureAwait(false);
        var route = $"sessions/{info.SessionId:D}/";
        var lease = new ProjectManagementClient(server.Connect(route, clientId, info.Token));
        var leaseLifetime = new CancellationTokenSource();
        var heartbeat = MaintainLeaseAsync(lease, info.TimeoutSeconds, serverId is not null, leaseLifetime.Token);
        RemoteProjectSession? session = null;
        try
        {
            session = await OpenCoreAsync(server, route, info.Token, clientId, ct, splitRendering ? projectId : null).ConfigureAwait(false);
            session._lease = lease;
            session._leaseLifetime = leaseLifetime;
            session._heartbeat = heartbeat;
            session._serverId = serverId;
            session.GlobalAssetEndpoint = RemoteAssetEndpoint.Global(server);
            var keys = server.Addresses.Select(uri => $"{uri.AbsoluteUri}projects/{projectId}/assets");
            if (serverId is { } id) keys = keys.Prepend($"{id:N}/projects/{projectId}/assets");
            session.ProjectAssetEndpoint = new(server, route + "assets", info.Token, projectId, keys);
            return session;
        }
        catch
        {
            if (session is not null) await session.CloseAsync().ConfigureAwait(false);
            else await StopLeaseAsync(lease, leaseLifetime, heartbeat).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task MaintainLeaseAsync(ProjectManagementClient lease, int timeoutSeconds, bool supportsFailover, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds / 3.0, 0.25, 30)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                using var ping = supportsFailover ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
                ping?.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds / 3.0, 0.25, 10)));
                try { await lease.SendAsync<EmptyResponse>(ProjectManagementOperation.RenewProjectSession, cancellationToken: ping?.Token ?? ct).ConfigureAwait(false); }
                catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.SessionNotFound or RenderErrorCode.Unauthorized) { return; }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                { if (ct.IsCancellationRequested) return; }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task CloseLeaseAsync(ProjectManagementClient lease)
    {
        await using (lease.ConfigureAwait(false))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await lease.SendAsync<EmptyResponse>(ProjectManagementOperation.CloseProjectSession, cancellationToken: timeout.Token).ConfigureAwait(false); }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.SessionNotFound) { }
            catch (Exception ex) { projectFrameCut.Shared.Logger.Log(ex, "Close remote project session"); }
        }
    }

    private static async Task StopLeaseAsync(ProjectManagementClient lease, CancellationTokenSource lifetime, Task heartbeat)
    {
        using (lifetime)
        {
            try
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await heartbeat.ConfigureAwait(false);
            }
            finally { await CloseLeaseAsync(lease).ConfigureAwait(false); }
        }
    }

    public static async Task<RemoteProjectSession> OpenAsync(
        Uri serverUri,
        string token,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverUri);
        string effectiveClientId = string.IsNullOrWhiteSpace(clientId) ? $"remote-editor-{Guid.NewGuid():N}" : clientId;
        string baseUri = serverUri.AbsoluteUri.TrimEnd('/');
        var server = new RemoteServerConnection(new Uri(baseUri + "/"), token);
        var session = await OpenCoreAsync(server, "", token, effectiveClientId, cancellationToken).ConfigureAwait(false);
        try
        {
            session.GlobalAssetEndpoint = RemoteAssetEndpoint.Global(server);
            var projectId = session.Project.ProjectUniqueId;
            session.ProjectAssetEndpoint = new(server, $"sessions/{session.State.Version.SessionId:D}/assets",
                projectId: projectId == Guid.Empty ? session.ProjectRoot : projectId.ToString("D"),
                legacyCacheKeys: [$"{baseUri}/project-assets/{session.ProjectRoot}"]);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RemoteProjectSession> OpenCoreAsync(RemoteServerConnection server, string route, string token,
        string clientId, CancellationToken cancellationToken, string? splitProjectId = null)
    {
        var editing = new EditingClient(server.Connect(route + "editing", clientId, token), clientId);
        try
        {
            EditingProjectState state;
            try
            {
                state = await editing.GetProjectStateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.SessionNotFound or RenderErrorCode.ProjectNotFound)
            {
                string? message = null;
                try { message = SettingsManager.SettingLocalizedResources.Remote_RpcServer_NoDefaultProject; } catch { }
                throw new InvalidOperationException(
                    message ?? "The remote RPC server has no project loaded. Open a project on the remote device first (or start it with --projectRoot), then try again.",
                    ex);
            }
            if (splitProjectId is not null)
                return await StartSplitSessionAsync(server, route, token, clientId, editing, state, splitProjectId, cancellationToken).ConfigureAwait(false);
            return new RemoteProjectSession(editing, new RenderClient(server.Connect(route + "render", clientId, token), clientId), state, (artifact, localProjectRoot, ct) =>
                DownloadArtifactAsync(server, route + "render", clientId, token, artifact, localProjectRoot, ct))
            {
                CacheServerId = server.CacheServerId
            };
        }
        catch
        {
            await editing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RemoteProjectSession> StartSplitSessionAsync(RemoteServerConnection server, string route, string token,
        string clientId, EditingClient editing, EditingProjectState state, string projectId, CancellationToken ct)
    {
        var project = Deserialize<ProjectJSONStructure>(state.ProjectJson);
        if (project.ProjectUniqueId != Guid.Empty) projectId = project.ProjectUniqueId.ToString("D");
        if (!Guid.TryParseExact(projectId, "D", out _) && (projectId.Length != 64 || !projectId.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Invalid remote project identifier.");
        var root = Path.Combine(MauiProgram.DataPath, "RenderCache", "Remoteing", server.CacheServerId.ToString("D"), projectId);
        Directory.CreateDirectory(root);
        ProjectCachePaths.Bind(root, root, pin: true);
        string readerId = clientId + "-render";
        var relay = new RemoteRenderStateRelay(server, route + "media", token,
            new EditingClient(server.Connect(route + "editing", readerId, token), readerId), state, root, projectId);
        try
        {
            var renderer = await StartLocalRendererAsync(relay, root, project.ProjectName, ct).ConfigureAwait(false);
            Logger.Log($"Local rendering started for remote project {projectId}.");
            return new RemoteProjectSession(editing, renderer.Client, state,
                (artifact, _, _) => Task.FromResult(RenderRpcBootstrap.ResolveArtifactPath(root, artifact)))
            {
                CacheServerId = server.CacheServerId, LocalRenderRoot = root, _localRenderer = renderer, _renderStateRelay = relay
            };
        }
        catch
        {
            ProjectCachePaths.Forget(root, releasePinned: true);
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RenderServerProcessManager> StartLocalRendererAsync(RemoteRenderStateRelay relay,
        string root, string? name, CancellationToken ct)
    {
        var renderer = new RenderServerProcessManager("projectFrameCut-split-render");
        try
        {
            await Task.Run(() => renderer.Start(root, projectName: name, cancellationToken: ct, editingRelay: relay), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return renderer;
        }
        catch
        {
            try { await renderer.ForceStopAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log(ex, "Stop split render worker after startup failure"); }
            throw;
        }
    }

    internal async Task<bool> RestartLocalRendererAsync(IRenderClient? expected, string projectName, CancellationToken ct)
    {
        await _rendererGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0 || !ReferenceEquals(Client, expected) ||
                LocalRenderRoot is not { } root || _renderStateRelay is not { } relay) return false;
            var previous = Interlocked.Exchange(ref _localRenderer, null);
            if (previous is not null) await previous.ForceStopAsync().ConfigureAwait(false);
            var renderer = await StartLocalRendererAsync(relay, root, projectName, ct).ConfigureAwait(false);
            Volatile.Write(ref _render, renderer.Client);
            Volatile.Write(ref _localRenderer, renderer);
            return true;
        }
        finally { _rendererGate.Release(); }
    }

    /// <summary>Pulls the latest editing state and adopts it.</summary>
    public async Task<EditingProjectState> ReloadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        State = await _editing.GetProjectStateAsync(cancellationToken).ConfigureAwait(false);
        return State;
    }

    public async Task<string> MaterializeArtifactAsync(
        RenderArtifact artifact,
        string localProjectRoot,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        return await _artifactResolver(artifact, localProjectRoot, cancellationToken).ConfigureAwait(false);
    }

    internal string GetArtifactCacheRoot(Guid projectId)
    {
        if (LocalRenderRoot is { } localRenderRoot) return localRenderRoot;
        var root = Path.Combine(MauiProgram.CachePath, "remoteConnection");
        if (_serverId is { } serverId) root = Path.Combine(root, serverId.ToString("N"));
        return Path.Combine(root, projectId.ToString("N"));
    }

    private static async Task<string> DownloadArtifactAsync(
        RemoteServerConnection server,
        string route,
        string clientId,
        string token,
        RenderArtifact artifact,
        string localProjectRoot,
        CancellationToken cancellationToken)
    {
        string localPath = RenderRpcBootstrap.ResolveArtifactPath(localProjectRoot, artifact);
        string? directory = Path.GetDirectoryName(localPath);
        if (directory is null) throw new InvalidDataException("The remote artifact path has no parent directory.");
        Directory.CreateDirectory(directory);

        if (File.Exists(localPath) && await MatchesArtifactAsync(localPath, artifact, cancellationToken).ConfigureAwait(false))
            return localPath;

        string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(localPath)}.download-{Guid.NewGuid():N}");
        try
        {
            await server.SendAsync(async (address, ct) =>
            {
                await using var transport = server.CreateHttpTransport(address, route, clientId, token);
                await using var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await transport.DownloadArtifactToAsync(new() { SessionId = artifact.SessionId, ArtifactId = artifact.ArtifactId },
                    output, ct).ConfigureAwait(false);
                return true;
            }, replayable: true, cancellationToken).ConfigureAwait(false);
            if (!await MatchesArtifactAsync(temporaryPath, artifact, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException($"Remote artifact validation failed for '{artifact.ProjectRelativePath}'.");
            File.Move(temporaryPath, localPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
        return localPath;
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            await _rendererGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_localRenderer is { } renderer) await renderer.DisposeAsync().ConfigureAwait(false);
                else if (_renderStateRelay is null) await Client.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _rendererGate.Release();
                if (LocalRenderRoot is { } root) ProjectCachePaths.Forget(root, releasePinned: true);
                try { if (_renderStateRelay is { } relay) await relay.DisposeAsync().ConfigureAwait(false); }
                finally { await _editing.DisposeAsync().ConfigureAwait(false); }
            }
        }
        finally
        {
            if (_lease is { } lease) await StopLeaseAsync(lease, _leaseLifetime!, _heartbeat!).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(RemoteProjectSession));
    }

    private static async Task<bool> MatchesArtifactAsync(
        string path,
        RenderArtifact artifact,
        CancellationToken cancellationToken)
    {
        if (artifact.Size >= 0 && new FileInfo(path).Length != artifact.Size) return false;
        if (string.IsNullOrWhiteSpace(artifact.ContentHash)) return true;
        await using var stream = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), artifact.ContentHash, StringComparison.OrdinalIgnoreCase);
    }

    private static T Deserialize<T>(string json)
        => JsonSerializer.Deserialize<T>(json, DraftPage.DraftJSONOption)
            ?? throw new InvalidDataException($"Remote project returned invalid {typeof(T).Name} JSON.");
}
