using projectFrameCut.Editing;
using System.Collections.Concurrent;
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
    private RemoteServerConnection? _http;
    private string _route = string.Empty;
    private string _sessionToken = string.Empty;
    private EditingSessionRole _managedRole = EditingSessionRole.Owner;
    private readonly object _externalSourceApprovalGate = new();
    private List<ProjectExternalSourceApproval> _externalSourceApprovals = [];
    private bool _externalSourceSelectionInitialized;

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
    internal bool IsLocalDaemon { get; private set; }
    internal bool IsLocalAssets => GlobalAssetEndpoint.UsesLocalSources;
    internal string? LocalRenderRoot { get; private init; }
    internal Task? LocalRendererExit => Volatile.Read(ref _localRenderer)?.WorkerExitTask;
    internal IReadOnlyDictionary<string, string>? CachedSources => _renderStateRelay?.CachedSources;
    internal string? FindCachedSource(string? source) => source is null ? null : CachedSources?.GetValueOrDefault(source);
    internal Guid? ServerId => _serverId;
    internal string? ServerName { get; private set; }
    internal IProjectServerConnection? Connection { get; private set; }
    internal string? ProjectId { get; private set; }
    public EditingSessionInfo? SessionInfo { get; private set; }
    public EditingSessionRole SessionRole => SessionInfo?.Role ?? _managedRole;
    public bool NeedsRecoveryChoice { get; private set; }
    public EditingProjectState? RecoverySavedTimeline { get; private set; }
    public EditingProjectState? RecoveryLatestSnapshot { get; private set; }

    internal List<ProjectExternalSourceApproval> GetExternalSourceApprovals()
    {
        lock (_externalSourceApprovalGate)
            return _externalSourceApprovals.Select(static source => new ProjectExternalSourceApproval
            {
                ImportId = source.ImportId,
                ManifestSha256 = source.ManifestSha256,
            }).ToList();
    }

    internal void SetExternalSourceApprovals(IEnumerable<ProjectExternalSourceApproval> approvals)
    {
        var selected = approvals.Select(static source => new ProjectExternalSourceApproval
        {
            ImportId = source.ImportId,
            ManifestSha256 = source.ManifestSha256,
        }).ToList();
        lock (_externalSourceApprovalGate) _externalSourceApprovals = selected;
    }

    internal bool HasExternalSourceSelection
    {
        get { lock (_externalSourceApprovalGate) return _externalSourceSelectionInitialized; }
    }

    internal void SetExternalSourceSelectionInitialized(bool initialized)
    {
        lock (_externalSourceApprovalGate) _externalSourceSelectionInitialized = initialized;
    }

    public static async Task<RemoteProjectSession> OpenManagedAsync(IProjectServerConnection server, string projectId, CancellationToken ct,
        bool splitRendering = false, string? localPath = null, ProjectOpenMode openMode = ProjectOpenMode.Default,
        string? clientDisplayName = null)
    {
        var clientId = $"remote-editor-{Guid.NewGuid():N}";
        var displayName = string.IsNullOrWhiteSpace(clientDisplayName)
            ? $"{Environment.MachineName} ({Environment.ProcessId})"
            : clientDisplayName.Trim();
        await using var manager = new ProjectManagementClient(server.Connect("projects", clientId));
        var info = await manager.SendAsync<ManagedProjectSessionInfo>(splitRendering ? ProjectManagementOperation.OpenEditingSession : ProjectManagementOperation.OpenProjectSession,
            new() { ProjectId = projectId, LocalPath = localPath ?? "", OpenMode = openMode, ClientDisplayName = displayName }, ct).ConfigureAwait(false);
        return await AttachLeaseAsync(server, info, clientId, projectId, splitRendering, localPath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a project package to a remote render server and opens a session that renders it there.
    /// </summary>
    public static async Task<RemoteProjectSession> OpenRenderUploadAsync(RemoteServerConnection server, string packagePath,
        IProgress<(long Sent, long Total)>? progress, CancellationToken cancellationToken)
    {
        var clientId = $"remote-render-{Guid.NewGuid():N}";
        await using var manager = new ProjectManagementClient(server.Connect("projects", clientId));
        long length = new FileInfo(packagePath).Length;
        var upload = await manager.SendAsync<RenderUploadInfo>(ProjectManagementOperation.BeginRenderUpload,
            new() { Name = Path.GetFileName(packagePath), Length = length }, cancellationToken).ConfigureAwait(false);
        bool opened = false;
        try
        {
            await UploadPackageAsync(packagePath, length, upload, manager, progress, cancellationToken).ConfigureAwait(false);
            var info = await manager.SendAsync<ManagedProjectSessionInfo>(ProjectManagementOperation.OpenRenderSession,
                new() { UploadId = upload.UploadId }, cancellationToken).ConfigureAwait(false);
            opened = true;
            var session = await AttachLeaseAsync(server, info, clientId, null, false, null, cancellationToken).ConfigureAwait(false);
            Logger.Log($"Remote render session {info.SessionId:D} opened on '{server.Name}'.");
            return session;
        }
        finally
        {
            if (!opened)
            {
                try { await manager.SendAsync<EmptyResponse>(ProjectManagementOperation.CancelRenderUpload, new() { UploadId = upload.UploadId }, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log(ex, "Cancel remote render upload"); }
            }
        }
    }

    private static async Task UploadPackageAsync(string path, long length, RenderUploadInfo upload, ProjectManagementClient client,
        IProgress<(long Sent, long Total)>? progress, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var buffer = new byte[Math.Max(1, upload.ChunkBytes)];
        long offset = 0;
        while (offset < length)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, length - offset);
            int read = 0;
            while (read < count)
            {
                int size = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct).ConfigureAwait(false);
                if (size <= 0) throw new EndOfStreamException("The project package changed while it was being uploaded.");
                read += size;
            }
            var chunk = buffer[..count];
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await client.SendAsync<EmptyResponse>(ProjectManagementOperation.AppendRenderUpload,
                        new() { UploadId = upload.UploadId, Offset = offset, Content = chunk }, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested
                    && ex is HttpRequestException or IOException or RenderPipeException)
                {
                    Logger.Log(ex, $"Retry remote render upload at offset {offset}");
                    await Task.Delay(300 * attempt, ct).ConfigureAwait(false);
                }
            }
            offset += count;
            progress?.Report((offset, length));
        }
        Logger.Log($"Remote render package uploaded to '{path}' ({length:N0} bytes).");
    }

    private static async Task<RemoteProjectSession> AttachLeaseAsync(IProjectServerConnection server, ManagedProjectSessionInfo info,
        string clientId, string? projectId, bool splitRendering, string? localPath, CancellationToken ct)
    {
        var serverId = server.Manifest?.ServerId;
        var route = $"sessions/{info.SessionId:D}/";
        var lease = new ProjectManagementClient(server.Connect(route, clientId, info.Token));
        var leaseLifetime = new CancellationTokenSource();
        var heartbeat = MaintainLeaseAsync(lease, info.TimeoutSeconds, serverId is not null, leaseLifetime.Token);
        RemoteProjectSession? session = null;
        try
        {
            session = await OpenCoreAsync(server, route, info.Token, clientId, ct, splitRendering ? projectId : null, localPath).ConfigureAwait(false);
            session._lease = lease;
            session._leaseLifetime = leaseLifetime;
            session._heartbeat = heartbeat;
            session._serverId = serverId;
            session.ServerName = server.Name;
            session._http = server as RemoteServerConnection;
            session._route = route;
            session._sessionToken = info.Token;
            session._managedRole = info.Role;
            session.NeedsRecoveryChoice = info.NeedsRecoveryChoice;
            session.RecoverySavedTimeline = info.SavedTimeline;
            session.RecoveryLatestSnapshot = info.LatestSnapshot;
            session.Connection = server;
            session.ProjectId = projectId;
            session.IsLocalDaemon = server.IsLocalDaemon;
            session.GlobalAssetEndpoint = server.IsLocalDaemon
                ? new(server, route + "editing", info.Token)
                : RemoteAssetEndpoint.Global(server);
            if (server.IsLocalDaemon)
            {
                session.ProjectAssetEndpoint = new(server, route + "editing", info.Token, project: true);
            }
            else
            {
                var effectiveProjectId = splitRendering && session.Project.ProjectUniqueId != Guid.Empty
                    ? session.Project.ProjectUniqueId.ToString("D") : projectId;
                var keys = server.Addresses.Select(uri => $"{uri.AbsoluteUri}projects/{effectiveProjectId}/assets");
                if (serverId is { } id) keys = keys.Prepend($"{id:N}/projects/{effectiveProjectId}/assets");
                session.ProjectAssetEndpoint = new(server, route + "assets", info.Token, effectiveProjectId, keys);
            }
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
                catch (Exception ex) when (ex is HttpRequestException or RenderPipeException or OperationCanceledException)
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
            session.Connection = server;
            session.ServerName = server.Name;
            session._serverId = server.Manifest?.ServerId;
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static Task<RemoteProjectSession> OpenLocalRpcAsync(
        string tokenOrEndpointTemplate,
        string? token = null,
        string? clientId = null,
        CancellationToken cancellationToken = default)
        => OpenLocalRpcAsync(LocalRpcServerConnection.Parse(tokenOrEndpointTemplate, token), clientId, cancellationToken);

    internal static async Task<RemoteProjectSession> OpenLocalRpcAsync(
        LocalRpcServerConnection server,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        string effectiveClientId = string.IsNullOrWhiteSpace(clientId) ? $"local-rpc-editor-{Guid.NewGuid():N}" : clientId;
        var editing = new EditingClient(server.Connect("editing", effectiveClientId, server.Token), effectiveClientId);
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
                    message ?? "The local RPC server has no project loaded. Open a project on the server first, then try again.",
                    ex);
            }

            EditingSessionInfo? sessionInfo = null;
            try
            {
                sessionInfo = await editing.GetSessionInfoAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported) { }

            IRenderClient? render = null;
            try
            {
                render = new RenderClient(server.Connect("render", effectiveClientId, server.Token), effectiveClientId);
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var capabilities = await render.GetCapabilitiesAsync(probeTimeout.Token).ConfigureAwait(false);
                if (!capabilities.Operations.Contains(nameof(RenderOperation.OpenProject)))
                {
                    await render.DisposeAsync().ConfigureAwait(false);
                    render = null;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && RenderRpcBootstrap.SupportsCliRenderProcess)
            {
                Logger.Log(ex, "Local RPC render endpoint is unavailable or does not expose project rendering; using local split renderer");
                if (render is not null)
                {
                    try { await render.DisposeAsync().ConfigureAwait(false); } catch { }
                    render = null;
                }
            }

            RemoteProjectSession session;
            if (render is not null)
            {
                var artifactRoot = state.ProjectRoot;
                session = new RemoteProjectSession(editing, render, state,
                    (artifact, _, _) => Task.FromResult(RenderRpcBootstrap.ResolveArtifactPath(artifactRoot, artifact)))
                {
                    CacheServerId = server.CacheServerId,
                    IsLocalDaemon = false,
                    SessionInfo = sessionInfo,
                    Connection = server,
                    ServerName = server.Name,
                };
            }
            else
            {
                if (!RenderRpcBootstrap.SupportsCliRenderProcess)
                    throw new InvalidOperationException("The local RPC render endpoint does not support project rendering on this platform.");
                string splitProjectId = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(state.ProjectRoot)));
                session = await StartSplitSessionAsync(server, "", server.Token, effectiveClientId, editing, state, splitProjectId,
                    cancellationToken, shareEditingClient: true).ConfigureAwait(false);
                session.SessionInfo = sessionInfo;
            }

            session.GlobalAssetEndpoint = new(server, "editing", server.Token, sharedClient: editing);
            session.ProjectAssetEndpoint = new(server, "editing", server.Token, project: true, sharedClient: editing);
            return session;
        }
        catch
        {
            await editing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RemoteProjectSession> OpenCoreAsync(IProjectServerConnection server, string route, string token,
        string clientId, CancellationToken cancellationToken, string? splitProjectId = null, string? localPath = null)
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
            EditingSessionInfo? sessionInfo = null;
            try
            {
                sessionInfo = await editing.GetSessionInfoAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported) { }
            if (splitProjectId is not null)
            {
                var splitSession = await StartSplitSessionAsync(server, route, token, clientId, editing, state, splitProjectId, cancellationToken).ConfigureAwait(false);
                splitSession.SessionInfo = sessionInfo;
                return splitSession;
            }
            var artifactRoot = state.ProjectRoot;
            return new RemoteProjectSession(editing, new RenderClient(server.Connect(route + "render", clientId, token), clientId), state,
                server.UsesLocalFilesystem
                    ? (artifact, _, _) => Task.FromResult(RenderRpcBootstrap.ResolveArtifactPath(artifactRoot, artifact))
                    : (artifact, localProjectRoot, ct) => DownloadArtifactAsync((RemoteServerConnection)server, route + "render", clientId, token, artifact, localProjectRoot, ct))
            {
                CacheServerId = server.CacheServerId,
                IsLocalDaemon = server.IsLocalDaemon,
                SessionInfo = sessionInfo,
            };
        }
        catch
        {
            await editing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RemoteProjectSession> StartSplitSessionAsync(IProjectServerConnection server, string route, string token,
        string clientId, EditingClient editing, EditingProjectState state, string projectId, CancellationToken ct,
        bool shareEditingClient = false)
    {
        var project = Deserialize<ProjectJSONStructure>(state.ProjectJson);
        if (project.ProjectUniqueId != Guid.Empty) projectId = project.ProjectUniqueId.ToString("D");
        if (!Guid.TryParseExact(projectId, "D", out _) && (projectId.Length != 64 || !projectId.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Invalid remote project identifier.");
        var root = server.UsesLocalFilesystem
            ? ProjectOpenLock.Canonicalize(state.ProjectRoot)
            : Path.Combine(MauiProgram.DataPath, "RenderCache", "Remoteing", server.CacheServerId.ToString("D"), projectId);
        Directory.CreateDirectory(root);
        if (server.UsesLocalFilesystem)
            ProjectCachePaths.Initialize(root, project.ProjectName);
        else
            ProjectCachePaths.Bind(root, root, pin: true);
        string readerId = clientId + "-render";
        var relayEditing = shareEditingClient
            ? editing
            : new EditingClient(server.Connect(route + "editing", readerId, token), readerId);
        var relay = new RemoteRenderStateRelay(server.UsesLocalFilesystem ? null : (RemoteServerConnection)server, route + "media", token,
            relayEditing, state, root, projectId,
            preferLocalMedia: server.UsesLocalFilesystem, allowAdditionalEditingPipes: server.IsLocalDaemon,
            ownsEditing: !shareEditingClient);
        try
        {
            var renderer = await StartLocalRendererAsync(relay, root, project.ProjectName, server.IsLocalDaemon, ct).ConfigureAwait(false);
            Logger.Log($"Local rendering started for remote project {projectId}.");
            return new RemoteProjectSession(editing, renderer.Client, state,
                (artifact, _, _) => Task.FromResult(RenderRpcBootstrap.ResolveArtifactPath(root, artifact)))
            {
                CacheServerId = server.CacheServerId, LocalRenderRoot = root, _localRenderer = renderer, _renderStateRelay = relay,
                IsLocalDaemon = server.IsLocalDaemon,
                Connection = server, ProjectId = string.IsNullOrEmpty(projectId) ? null : projectId,
                ServerName = server.Name, _http = server as RemoteServerConnection, _route = route, _sessionToken = token,
                _serverId = server.Manifest?.ServerId,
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
        string root, string? name, bool allowExternalRpc, CancellationToken ct)
    {
        var renderer = new RenderServerProcessManager("projectFrameCut-split-render");
        try
        {
            await Task.Run(() => renderer.Start(root, projectName: name, cancellationToken: ct, editingRelay: relay,
                confirmExternalSources: true, allowExternalRpc: allowExternalRpc), ct).ConfigureAwait(false);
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
            var renderer = await StartLocalRendererAsync(relay, root, projectName, IsLocalDaemon, ct).ConfigureAwait(false);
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

    /// <summary>Reopens the project on the server using the snapshot the user chose for recovery.</summary>
    public async Task<EditingProjectState> ConfirmRecoveryAsync(bool useSavedTimeline, Guid recoverySnapshotId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        if (_lease is null) throw new NotSupportedException("This project session cannot confirm recovery choices.");
        var opened = await _lease.SendAsync<OpenEditingProjectResponse>(ProjectManagementOperation.ConfirmProjectRecovery, new()
        {
            UseSavedTimeline = useSavedTimeline,
            RecoverySnapshotId = recoverySnapshotId
        }, cancellationToken).ConfigureAwait(false);
        State = opened.State;
        NeedsRecoveryChoice = opened.NeedsRecoveryChoice;
        if (!NeedsRecoveryChoice)
        {
            RecoverySavedTimeline = null;
            RecoveryLatestSnapshot = null;
        }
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

    /// <summary>
    /// Downloads the project state and every render media file into a self-contained local project
    /// directory, so the project can be packaged and uploaded to another server for rendering.
    /// </summary>
    internal async Task<string> MaterializeProjectAsync(string mirrorRoot, Action<long, long>? progress, CancellationToken ct)
    {
        ThrowIfClosed();
        if (IsLocalDaemon || IsLocalAssets) return ProjectRoot;
        var http = _http ?? throw new NotSupportedException("This remote session cannot download project media.");
        if (_route.Length == 0) throw new NotSupportedException("This server does not support packaging remote projects.");
        var project = Project;
        var draft = Draft;
        var assets = Assets;
        var state = await _editing.GetRenderProjectStateAsync(new()
        {
            ProjectRoot = ProjectRoot,
            SessionId = State.Version.SessionId,
            IncludeMedia = true,
        }, ct).ConfigureAwait(false);
        var mediaFiles = state.Media ?? [];
        var media = mediaFiles.Where(file => file.Id.Length > 0).DistinctBy(file => file.Id).ToArray();
        var cache = new RemoteAssetCache(MauiProgram.DataPath);
        var projectKey = project.ProjectUniqueId != Guid.Empty ? project.ProjectUniqueId.ToString("D")
            : Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ProjectRoot)))[..16];
        var files = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        long completed = 0;
        progress?.Invoke(0, media.Length);
        await Parallel.ForEachAsync(media, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (file, token) =>
            {
                files[file.Id] = await http.SendAsync((address, download) => cache.DownloadAsync(
                    new Uri(address, _route + "media"), _sessionToken, http.CacheServerId, file.Id, thumbnail: false, download,
                    progress: null, projectId: projectKey, expectedETag: file.ETag), replayable: true, token).ConfigureAwait(false);
                progress?.Invoke(Interlocked.Increment(ref completed), media.Length);
            }).ConfigureAwait(false);

        Directory.CreateDirectory(mirrorRoot);
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedAssets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in mediaFiles.GroupBy(file => file.Id))
        {
            if (!files.TryGetValue(group.Key, out var local) || !File.Exists(local)) continue;
            var first = group.First();
            if (first.ProjectRelativePath.Length > 0) CopyMirrorFile(local, mirrorRoot, first.ProjectRelativePath);
            foreach (var entry in group)
            {
                int index = entry.Source.Length > 1 && entry.Source[0] == '$'
                    ? assets.FindIndex(asset => string.Equals(asset.AssetId, entry.Source[1..], StringComparison.Ordinal))
                    : -1;
                if (index >= 0)
                {
                    var asset = assets[index];
                    var relative = $"asset/{asset.AssetId}{SafeExtension(local)}";
                    CopyMirrorFile(local, mirrorRoot, relative);
                    assets[index] = asset with
                    {
                        Path = relative, IsReference = false, ThumbnailPath = null, SourceHash = null,
                        RemoteSource = null, FilePayloadId = null,
                    };
                    usedAssets.Add(asset.AssetId!);
                }
                else if (entry.Source.Length > 1 && entry.Source[0] is not ('$' or '#'))
                {
                    var relative = $"remote-links/{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(entry.Source)))[..16].ToLowerInvariant()}{SafeExtension(local)}";
                    CopyMirrorFile(local, mirrorRoot, relative);
                    replacements[entry.Source] = relative;
                }
            }
        }

        var missing = ProjectAssetFile.ReferencedAssetIds(draft).Where(id => !usedAssets.Contains(id)).ToArray();
        if (missing.Length > 0) throw new RemoteProjectMediaException(missing);
        project.NormallyExited = true;
        File.WriteAllText(Path.Combine(mirrorRoot, "project.pjfc"), JsonSerializer.Serialize(project, DraftPage.DraftJSONOption));
        File.WriteAllText(Path.Combine(mirrorRoot, "timeline.json"),
            RemoteRenderPackage.RewriteJsonPaths(State.TimelineJson, replacements, clearUnresolvedSources: true));
        File.WriteAllText(Path.Combine(mirrorRoot, "assets.json"),
            JsonSerializer.Serialize(assets.Where(asset => asset.AssetId is { } id && usedAssets.Contains(id)).ToList(), DraftPage.DraftJSONOption));
        Logger.Log($"Remote project materialized into '{mirrorRoot}' ({media.Length} media file(s), {replacements.Count} linked path(s)).");
        return mirrorRoot;
    }

    private static void CopyMirrorFile(string source, string root, string relative)
    {
        var normalized = relative.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("The remote project returned an invalid media path.");
        var destination = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
        if (!ProjectCachePaths.IsUnder(destination, root)) throw new InvalidDataException("The remote project returned a media path outside the project.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, true);
    }

    private static string SafeExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Length is > 1 and <= 16 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : string.Empty;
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

/// <summary>Raised when some project assets cannot be downloaded from the source server.</summary>
internal sealed class RemoteProjectMediaException(IReadOnlyList<string> missing)
    : Exception($"{missing.Count} project asset(s) could not be downloaded from the server.")
{
    internal IReadOnlyList<string> MissingAssets { get; } = missing;
}
