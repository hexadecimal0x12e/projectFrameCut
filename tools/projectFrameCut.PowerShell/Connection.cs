using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.PowerShell;

internal sealed record RpcEndpoints(
    string EditingPipeName,
    string EditingToken,
    string RenderingPipeName,
    string RenderingToken,
    string ClientId,
    string ExecutablePath = "pjfc");

internal sealed class ProjectBatch
{
    internal required Guid Id { get; init; }
    internal required ProjectDocument Document { get; set; }
    internal required long BaseRevision { get; init; }
    internal int OperationCount { get; set; }
    internal HashSet<Guid> InitialClipIds { get; init; } = [];
    internal Dictionary<string, string> PendingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class Connection : IDisposable
{
    private static readonly ConditionalWeakTable<Runspace, Connection> Connections = new();
    private readonly Runspace _runspace;

    internal EditingChannel Editing { get; }
    internal RenderClient Render { get; }
    internal string ClientId { get; }
    internal string PjfcExecutablePath { get; }
    private string? _userDataRoot;
    internal string UserDataRoot => _userDataRoot ??= OfflineProjectService.GetUserDataRoot(PjfcExecutablePath, CancellationToken.None);
    internal string SessionId => EditingSessionId.ToString("D");
    internal Guid EditingSessionId { get; private set; }
    internal long EditingRevision { get; private set; }
    internal Guid SnapshotId { get; private set; }
    internal bool SupportsEditing => true;
    internal ProjectDocument Cached { get; private set; }
    internal ProjectBatch? Batch { get; private set; }
    /// <summary>Tracks created by this connection. The protocol does not persist empty tracks,
    /// so they are re-applied after every state refresh.</summary>
    internal HashSet<int> SessionTracks { get; } = [];
    internal ProjectDocument Current => Batch?.Document ?? Cached;
    internal long DocumentVersion { get; private set; }
    internal Guid RenderSessionId { get; private set; }
    private readonly RemoteProjectTransport? _remoteRenderTransport;
    private readonly RemoteProjectLease? _remoteLease;
    private long _renderDocumentVersion = -1;

    internal RemoteProjectServer? RemoteServer { get; }
    internal bool IsRemote => RemoteServer is not null;
    internal Guid RemoteSessionId => _remoteLease?.SessionId ?? Guid.Empty;
    internal string? RemoteProjectId => _remoteLease?.ProjectId;

    private Connection(EditingChannel editing, RenderClient render, string clientId, ProjectDocument document,
        string executablePath, RemoteProjectServer? remoteServer = null,
        RemoteProjectTransport? remoteRenderTransport = null, RemoteProjectLease? remoteLease = null)
    {
        Editing = editing;
        Render = render;
        ClientId = clientId;
        PjfcExecutablePath = executablePath;
        Cached = document;
        RemoteServer = remoteServer;
        _remoteRenderTransport = remoteRenderTransport;
        _remoteLease = remoteLease;
        _runspace = Runspace.DefaultRunspace;
        UpdateVersion(document);
    }

    internal static Connection CurrentConnection => Connections.TryGetValue(Runspace.DefaultRunspace, out var connection)
        ? connection : throw new InvalidOperationException("Run Connect-ProjectFrameCut first.");

    private static void Replace(Connection connection)
    {
        Disconnect();
        Connections.Add(connection._runspace, connection);
        connection._runspace.StateChanged += connection.StateChanged;
    }

    private void StateChanged(object? sender, RunspaceStateEventArgs e)
    {
        if (e.RunspaceStateInfo.State is RunspaceState.Closed or RunspaceState.Broken) Dispose();
    }

    internal static void Disconnect()
    {
        if (Connections.TryGetValue(Runspace.DefaultRunspace, out var connection)) connection.Dispose();
    }

    internal static Connection Open(RpcEndpoints endpoints, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpoints.EditingPipeName))
            throw new ArgumentException("The editing channel pipe name is required.");
        if (string.IsNullOrWhiteSpace(endpoints.RenderingPipeName))
            throw new ArgumentException("The rendering channel pipe name is required.");
        if (string.IsNullOrWhiteSpace(endpoints.EditingToken) || string.IsNullOrWhiteSpace(endpoints.RenderingToken))
            throw new ArgumentException("Both RPC channels require a pipe token.");
        var clientId = string.IsNullOrWhiteSpace(endpoints.ClientId) ? $"powershell-{Guid.NewGuid():N}" : endpoints.ClientId;
        var editing = new EditingChannel(endpoints.EditingPipeName, endpoints.EditingToken, clientId);
        var renderTransport = new NamedPipeRenderClientTransport(endpoints.RenderingPipeName, endpoints.RenderingToken, clientId);
        var render = new RenderClient(renderTransport, clientId);
        return OpenCore(editing, render, clientId, endpoints.ExecutablePath, null, null, null, cancellationToken);
    }

    /// <summary>
    /// Opens a connection through HTTP. <paramref name="route"/> is empty for the
    /// single-project endpoint, or <c>sessions/&lt;id&gt;/</c> for a managed project session.
    /// </summary>
    internal static Connection OpenRemote(RemoteProjectServer server, string route, string token,
        RemoteProjectLease? lease, CancellationToken cancellationToken)
    {
        var clientId = $"powershell-{Guid.NewGuid():N}";
        if (server.IsDaemon)
        {
            var daemonEditing = server.CreateTransport(route + "editing", token, clientId);
            var daemonRender = server.CreateTransport(route + "render", token, clientId);
            var daemonChannel = new EditingChannel(daemonEditing, clientId);
            var daemonRenderClient = new RenderClient(daemonRender, clientId);
            return OpenCore(daemonChannel, daemonRenderClient, clientId, "pjfc", server, null, lease, cancellationToken);
        }
        Uri baseUri = RemoteServerAddress.Combine(server.Address, route);
        var editingTransport = new RemoteProjectTransport(new Uri(baseUri, "editing/"), token, clientId);
        var renderTransport = new RemoteProjectTransport(new Uri(baseUri, "render/"), token, clientId);
        var editing = new EditingChannel(editingTransport, clientId);
        var render = new RenderClient(renderTransport, clientId);
        return OpenCore(editing, render, clientId, "pjfc", server, renderTransport, lease, cancellationToken);
    }

    private static Connection OpenCore(EditingChannel editing, RenderClient render, string clientId, string executablePath,
        RemoteProjectServer? remoteServer, RemoteProjectTransport? remoteRenderTransport, RemoteProjectLease? remoteLease,
        CancellationToken cancellationToken)
    {
        EditingChannel? pendingEditing = editing;
        RenderClient? pendingRender = render;
        try
        {
            var capabilities = editing.GetCapabilitiesAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
            if (!capabilities.Operations.Contains(nameof(EditingOperation.GetProjectState)))
                throw new NotSupportedException("The editing channel does not expose project state.");

            var state = editing.GetProjectStateAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(state.ProjectRoot))
                throw new InvalidOperationException("No project is open in the editing server.");
            var document = ProjectDocument.Load(state);
            document.SnapshotId = state.Version?.SnapshotId ?? Guid.Empty;

            // The render channel is looked up lazily, but a channel that cannot render frames is useless
            // for this module, so validate it during connect.
            _ = render.GetCapabilitiesAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

            var connection = new Connection(editing, render, clientId, document, executablePath,
                remoteServer, remoteRenderTransport, remoteLease);
            pendingEditing = null;
            pendingRender = null;
            Replace(connection);
            return connection;
        }
        finally
        {
            if (pendingEditing is not null) pendingEditing.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (pendingRender is not null) pendingRender.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private void UpdateVersion(ProjectDocument document)
    {
        EditingSessionId = document.EditingSessionId;
        EditingRevision = document.Revision;
        SnapshotId = document.SnapshotId;
        DocumentVersion++;
    }

    internal void UpdateVersion(EditingRevision revision)
    {
        EditingSessionId = revision.SessionId;
        EditingRevision = revision.Revision;
        SnapshotId = revision.SnapshotId;
        DocumentVersion++;
    }

    internal void Refresh(CancellationToken cancellationToken)
    {
        if (Batch is not null) return;
        var state = Editing.GetProjectStateAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        if (state.Version is { } version)
        {
            EditingSessionId = version.SessionId;
            EditingRevision = version.Revision;
            SnapshotId = version.SnapshotId;
        }
        Cached.UpdateFrom(state);
        ApplySessionTracks(Cached);
        DocumentVersion++;
    }

    private void ApplySessionTracks(ProjectDocument document)
    {
        foreach (var track in SessionTracks) document.ExtraTracks.Add(track);
    }

    internal void ReapplySessionTracks(ProjectDocument document) => ApplySessionTracks(document);

    internal EditingRevision RefreshAfterWrite(EditingRevision? expected, CancellationToken cancellationToken)
    {
        if (Batch is not null)
        {
            if (expected is not null) UpdateVersion(expected);
            return expected ?? new EditingRevision
            {
                SessionId = EditingSessionId,
                Revision = EditingRevision,
                SnapshotId = SnapshotId,
                IsDirty = Cached.IsDirty,
            };
        }

        EditingProjectState state;
        int delayMs = 15;
        while (true)
        {
            state = Editing.GetProjectStateAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
            var version = state.Version;
            bool synced = expected is null
                || version is null
                || (expected.SessionId != Guid.Empty && version.SessionId != expected.SessionId)
                || (version.Revision >= expected.Revision
                    && (expected.SnapshotId == Guid.Empty || version.SnapshotId != Guid.Empty));
            if (synced) break;
            cancellationToken.ThrowIfCancellationRequested();
            Task.Delay(delayMs, cancellationToken).GetAwaiter().GetResult();
            delayMs = Math.Min(delayMs * 2, 100);
        }

        Cached.UpdateFrom(state);
        ApplySessionTracks(Cached);
        if (state.Version is { } latest)
        {
            UpdateVersion(latest);
            return latest;
        }

        DocumentVersion++;
        return expected ?? new EditingRevision
        {
            SessionId = EditingSessionId,
            Revision = EditingRevision,
            SnapshotId = SnapshotId,
            IsDirty = Cached.IsDirty,
        };
    }

    internal EditingRevision Apply(ProjectDocument document, string reason, CancellationToken cancellationToken, bool noSave = false, bool autoSave = false)
    {
        EditingRevision revision;
        if (noSave)
        {
            revision = Editing.ApplyDraftStateAsync(document.CreateDraft(reason, ClientId, noSave: true, autoSave), cancellationToken)
                .AsTask().GetAwaiter().GetResult();
        }
        else
        {
            var request = new SaveEditingProjectRequest
            {
                State = document.CreateDraft(reason, ClientId, noSave: false, autoSave),
                NoSlot = false,
                PendingOnly = false,
            };
            revision = Editing.SaveProjectAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        }
        document.Revision = revision.Revision;
        document.SnapshotId = revision.SnapshotId;
        document.IsDirty = revision.IsDirty;
        if (Batch is not null) Batch.OperationCount++;
        return RefreshAfterWrite(revision, cancellationToken);
    }

    internal EditingRevision Save(ProjectDocument document, string reason, CancellationToken cancellationToken)
    {
        var request = new SaveEditingProjectRequest
        {
            State = document.CreateDraft(reason, ClientId, noSave: false),
            PendingOnly = false,
        };
        var revision = Editing.SaveProjectAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        document.Revision = revision.Revision;
        document.SnapshotId = revision.SnapshotId;
        document.IsDirty = revision.IsDirty;
        return RefreshAfterWrite(revision, cancellationToken);
    }

    internal ProjectHistory GetHistory(CancellationToken cancellationToken)
        => Editing.GetProjectHistoryAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    internal EditingSessionInfo GetSessionInfo(CancellationToken cancellationToken)
        => Editing.GetSessionInfoAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    internal EditingSessionListResponse ListSessions(CancellationToken cancellationToken)
        => Editing.ListEditingSessionsAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    internal CreateEditingSessionResponse CreateEditingSession(CreateEditingSessionRequest request, CancellationToken cancellationToken)
        => Editing.CreateEditingSessionAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();

    internal void RevokeEditingSession(RevokeEditingSessionRequest request, CancellationToken cancellationToken)
    {
        _ = Editing.RevokeEditingSessionAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        Refresh(cancellationToken);
    }

    internal ClipLockListResponse GetClipLocks(CancellationToken cancellationToken)
        => Editing.GetClipLocksAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    internal ClipLockMutationResponse AcquireClipLocks(AcquireClipLocksRequest request, CancellationToken cancellationToken)
        => Editing.AcquireClipLocksAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();

    internal ClipLockMutationResponse ReleaseClipLocks(ReleaseClipLocksRequest request, CancellationToken cancellationToken)
    {
        var result = Editing.ReleaseClipLocksAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        if (request.Rollback || result.SnapshotCommitted) RefreshAfterWrite(result.Version, cancellationToken);
        else if (result.Version is { } version) UpdateVersion(version);
        return result;
    }

    internal SlaveProfileStateResponse AcquireShadowEdit(AcquireShadowEditRequest request, CancellationToken cancellationToken)
    {
        var result = Editing.AcquireShadowEditAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        if (result.Version is { } version && request.OnBehalfOfSessionId == Guid.Empty)
            UpdateVersion(version);
        return result;
    }

    internal EditingProjectState SyncSlaveProfile(SyncSlaveProfileRequest request, CancellationToken cancellationToken)
    {
        var state = Editing.SyncSlaveProfileAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        if (request.OnBehalfOfSessionId == Guid.Empty)
        {
            if (state.Version is { } version)
                UpdateVersion(version);
            Cached.UpdateFrom(state);
            ApplySessionTracks(Cached);
        }
        return state;
    }

    internal CreateEditingSessionResponse CreateSessionPipe(Guid sessionId, IReadOnlyList<string> additionalSids, CancellationToken cancellationToken)
    {
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _ = Editing.CreateAdditionalPipeAsync(new CreateEditingPipeRequest
        {
            Token = token,
            TargetSessionId = sessionId,
            AdditionalSids = additionalSids.ToList(),
        }, cancellationToken).AsTask().GetAwaiter().GetResult();
        var sessions = Editing.ListEditingSessionsAsync(cancellationToken).AsTask().GetAwaiter().GetResult().Sessions;
        var info = sessions.FirstOrDefault(s => s.SessionId == sessionId) ?? new EditingSessionInfo { SessionId = sessionId, PipeToken = token };
        return new CreateEditingSessionResponse
        {
            Session = info,
            Token = token,
            PipeName = RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix,
        };
    }

    internal EditingRevision Navigate(EditingOperation operation, Guid snapshotId, CancellationToken cancellationToken)
    {
        var revision = (operation switch
        {
            EditingOperation.Undo => Editing.UndoAsync(cancellationToken),
            EditingOperation.Redo => Editing.RedoAsync(cancellationToken),
            EditingOperation.RestoreSnapshot => Editing.RestoreSnapshotAsync(snapshotId, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        }).AsTask().GetAwaiter().GetResult();
        return RefreshAfterWrite(revision, cancellationToken);
    }

    internal void BeginBatch(CancellationToken cancellationToken)
    {
        Refresh(cancellationToken);
        var document = Cached.Copy();
        ApplySessionTracks(document);
        Batch = new ProjectBatch
        {
            Id = Guid.NewGuid(),
            Document = document,
            BaseRevision = EditingRevision,
            InitialClipIds = Cached.Clips.OfType<JsonObject>().Select(c => ProjectDocument.GetGuid(c, "Id")).ToHashSet(),
        };
    }

    internal void CancelBatch()
    {
        Batch = null;
        _renderDocumentVersion = -1;
    }

    internal (Guid BatchId, int OperationCount, Guid SnapshotId) CompleteBatch(string reason, bool asClipGroup,
        CancellationToken cancellationToken)
    {
        var batch = Batch ?? throw new InvalidOperationException("No project batch is active.");
        try
        {
            if (asClipGroup && batch.OperationCount > 0) ProjectSession.GroupNewBatchClips(batch);
            var request = new SaveEditingProjectRequest
            {
                State = batch.Document.CreateDraft(reason, ClientId, noSave: false),
                PendingOnly = false,
            };
            var revision = Editing.SaveProjectAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
            foreach (var track in batch.Document.ExtraTracks) SessionTracks.Add(track);
            Batch = null;
            _renderDocumentVersion = -1;
            var synced = RefreshAfterWrite(revision, cancellationToken);
            return (batch.Id, batch.OperationCount, synced.SnapshotId);
        }
        finally
        {
            Batch = null;
            _renderDocumentVersion = -1;
        }
    }

    internal Guid EnsureRenderSession(CancellationToken cancellationToken)
    {
        var document = Current;
        var sessionId = RenderSessionId == Guid.Empty ? Guid.NewGuid() : RenderSessionId;
        if (_renderDocumentVersion == DocumentVersion) return sessionId;
        var request = new OpenProjectRequest
        {
            SessionId = sessionId,
            ProjectRoot = document.ProjectRoot,
            ProjectJson = document.EncodeProject(),
            TimelineJson = document.EncodeTimeline(),
            Assets = document.Assets.OfType<JsonObject>()
                .Where(asset => !string.IsNullOrWhiteSpace(ProjectDocument.GetString(asset, "AssetId")))
                .Select(asset => new AssetPathEntry
                {
                    AssetId = ProjectDocument.GetString(asset, "AssetId")!,
                    Path = ProjectDocument.GetString(asset, "Path") ?? "",
                }).ToList(),
            ProjectWidth = document.ProjectWidth(),
            ProjectHeight = document.ProjectHeight(),
            FrameRate = checked((int)document.FrameRate()),
            UseSuppliedState = true,
            EditingSessionId = EditingSessionId,
            EditingRevision = EditingRevision,
            // Remote project roots are paths on the server. The server owns external-source
            // approvals; reading the same path locally would be meaningless.
            AllowedExternalSources = IsRemote ? [] : ReadExternalSourceApprovals(document.ProjectRoot),
        };
        var session = Render.OpenProjectAsync(request, cancellationToken).AsTask().GetAwaiter().GetResult();
        RenderSessionId = session.SessionId;
        _renderDocumentVersion = DocumentVersion;
        return RenderSessionId;
    }

    private static List<ProjectExternalSourceApproval> ReadExternalSourceApprovals(string projectRoot)
    {
        var result = new List<ProjectExternalSourceApproval>();
        var path = Path.Combine(projectRoot, "externalSource", "index.json");
        if (!File.Exists(path)) return result;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("Assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return result;
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                if (!TryGet(asset, "ImportId", out var importId) || !Guid.TryParse(importId.GetString(), out var id)) continue;
                result.Add(new ProjectExternalSourceApproval
                {
                    ImportId = id,
                    ManifestSha256 = TryGet(asset, "ManifestSha256", out var hash) ? hash.GetString() ?? "" : "",
                });
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return result;

        static bool TryGet(JsonElement element, string name, out JsonElement value)
        {
            if (element.TryGetProperty(name, out value)) return true;
            if (element.TryGetProperty(char.ToLowerInvariant(name[0]) + name[1..], out value)) return true;
            value = default;
            return false;
        }
    }

    internal void CloseRenderSession(CancellationToken cancellationToken)
    {
        if (RenderSessionId == Guid.Empty) return;
        try { Render.CloseProjectAsync(RenderSessionId, cancellationToken).AsTask().GetAwaiter().GetResult(); }
        catch (Exception) { }
        RenderSessionId = Guid.Empty;
        _renderDocumentVersion = -1;
    }

    /// <summary>
    /// Resolves an artifact to a path that exists on this machine. Local connections use
    /// the path reported by the render backend. Remote connections download the artifact
    /// through the session's render endpoint into a temporary cache.
    /// </summary>
    internal string ResolveArtifactPath(RenderArtifact artifact, string projectRoot, CancellationToken cancellationToken)
    {
        if (_remoteRenderTransport is null)
            return string.IsNullOrWhiteSpace(artifact.FullPath)
                ? Path.Combine(projectRoot, artifact.ProjectRelativePath.Replace('/', Path.DirectorySeparatorChar))
                : artifact.FullPath;

        string relative = artifact.ProjectRelativePath.Replace('\\', '/').TrimStart('/');
        string fileName = Path.GetFileName(relative);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = artifact.ArtifactId.ToString("N") + ArtifactExtension(artifact.MediaType);
        string cacheRoot = Path.Combine(Path.GetTempPath(), "projectFrameCut.PowerShell", "artifacts",
            RemoteServer?.Manifest?.ServerId.ToString("N") ?? "single-project",
            RemoteSessionId == Guid.Empty ? "default" : RemoteSessionId.ToString("N"));
        Directory.CreateDirectory(cacheRoot);
        string path = Path.Combine(cacheRoot, $"{artifact.ArtifactId:N}-{fileName}");
        if (File.Exists(path) && (artifact.Size <= 0 || new FileInfo(path).Length == artifact.Size)) return path;

        string temporary = path + ".download-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                _remoteRenderTransport.DownloadArtifactToAsync(new ArtifactRequest
                {
                    SessionId = artifact.SessionId,
                    ArtifactId = artifact.ArtifactId,
                }, stream, cancellationToken).GetAwaiter().GetResult();
            }
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static string ArtifactExtension(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "video/mp4" => ".mp4",
        "audio/wav" => ".wav",
        _ => ".bin",
    };

    public void Dispose()
    {
        _runspace.StateChanged -= StateChanged;
        Connections.Remove(_runspace);
        try { CloseRenderSession(CancellationToken.None); } catch (Exception) { }
        try { Editing.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { Render.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { _remoteLease?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
    }
}

public abstract class CancellableCmdlet : PSCmdlet
{
    protected readonly CancellationTokenSource Cancellation = new();
    protected override void StopProcessing() => Cancellation.Cancel();
    protected override void EndProcessing() => Cancellation.Dispose();
    protected void Fail(Exception ex) => ThrowTerminatingError(new ErrorRecord(ex,
        ex is RenderRpcException rpc ? rpc.Error.Code.ToString() : ex.GetType().Name,
        ex is OperationCanceledException ? ErrorCategory.OperationStopped : ErrorCategory.InvalidOperation, null));
}

[Cmdlet(VerbsCommunications.Connect, "ProjectFrameCut", DefaultParameterSetName = "Authorize")]
public sealed class ConnectProjectFrameCutCommand : CancellableCmdlet
{
    [Parameter(Mandatory = true, ParameterSetName = "Authorize")] public string Name { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Authorize")] public string Author { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Authorize")] public string Purpose { get; set; } = "";
    [Parameter(ParameterSetName = "Authorize")]
    [Parameter(ParameterSetName = "Persistent")]
    public string ExecutablePath { get; set; } = "pjfc";
    [Parameter(ParameterSetName = "Authorize")] public string? RequestDirectory { get; set; }
    [Parameter(ParameterSetName = "Authorize")][ValidateNotNullOrEmpty()] public string[] AddSID { get; set; } = [];
    [Parameter(Mandatory = true, ParameterSetName = "Persistent")] public Guid ClientId { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Persistent")] public string PrivateKey { get; set; } = "";
    [Parameter(ParameterSetName = "Persistent")] public string? PersistentRequestDirectory { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Id")] public string PipeId { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Pipe")] public string PipeName { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Server")] public string Server { get; set; } = "";
    [Parameter(ParameterSetName = "Server")] public string? ProjectId { get; set; }
    /// <summary>Open a background daemon session for a local project without launching the GUI.</summary>
    [Parameter(ParameterSetName = "Daemon")] public SwitchParameter Daemon { get; set; }
    [Parameter(Mandatory = true, Position = 0, ParameterSetName = "Daemon")]
    [Alias("Path")] public string Project { get; set; } = "";
    [Parameter(ParameterSetName = "Daemon")] public string PjfcExecutablePath { get; set; } = "pjfc";
    [Parameter] public string Token { get; set; } = "";
    [Parameter][ValidateRange(5, 3600)] public int TimeoutSeconds { get; set; } = 300;

    protected override void ProcessRecord()
    {
        try
        {
            Cancellation.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            if (ParameterSetName == "Daemon")
            {
                RemoteProjectServer server = RemoteProjectServer.DiscoverDaemon(PjfcExecutablePath, Cancellation.Token);
                Connection managed = RemoteProjectConnector.StartManaged(server, Project, Cancellation.Token);
                WriteVerbose($"Connected to daemon project session {managed.RemoteSessionId:D} for '{managed.Current.ProjectRoot}'.");
                WriteObject(new PSObject(new
                {
                    SessionId = managed.SessionId,
                    RemoteSessionId = managed.RemoteSessionId,
                    ProjectId = managed.RemoteProjectId ?? Project,
                    ProjectRoot = managed.Current.ProjectRoot,
                    Server = "daemon",
                    Connected = true,
                }));
                return;
            }
            if (ParameterSetName == "Server")
            {
                RemoteProjectServer server = RemoteProjectServer.Discover(
                    RemoteServerAddress.Parse(Server), Token, Cancellation.Token);
                Connection connection;
                if (server.IsProjectServer)
                {
                    if (string.IsNullOrWhiteSpace(ProjectId))
                        throw new InvalidOperationException(
                            $"'{server.Address}' is a project server. Specify -ProjectId, or use Start-Project -Server ... -Project ... to open a session.");
                    connection = RemoteProjectConnector.StartManaged(server, ProjectId, Cancellation.Token);
                }
                else connection = RemoteProjectConnector.ConnectSingle(server, Cancellation.Token);
                WriteVerbose($"Connected to remote server {server.Address} (editing session {connection.SessionId}).");
                WriteObject(new PSObject(new
                {
                    SessionId = connection.SessionId,
                    RemoteSessionId = connection.RemoteSessionId,
                    ProjectId = connection.RemoteProjectId ?? ProjectId,
                    Server = server.Address.AbsoluteUri,
                    Connected = true,
                }));
                return;
            }

            RpcEndpoints endpoints;
            if (ParameterSetName is "Authorize" or "Persistent") endpoints = RequestEndpointsAsync().GetAwaiter().GetResult();
            else
            {
                // Both channels share one token; the editing and rendering servers append their
                // fixed suffixes to projectFrameCut-rpc-<token>.
                var token = string.IsNullOrWhiteSpace(Token)
                    ? (ParameterSetName == "Id" ? PipeId : DeriveToken(PipeName))
                    : Token;
                if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("PipeId or Token is required.");
                if (token.Length != 64 || !token.All(Uri.IsHexDigit))
                    throw new ArgumentException("The pipe token must contain 64 hexadecimal characters.");
                endpoints = new(RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix, token,
                    RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.RenderingPipeSuffix, token,
                    $"powershell-{Guid.NewGuid():N}", ExecutablePath);
            }
            var sessionId = Connection.Open(endpoints, Cancellation.Token).SessionId;
            WriteVerbose($"Connected to editing session {sessionId} and its rendering channel.");
            WriteObject(new PSObject(new { SessionId = sessionId, Connected = true }));
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static string DeriveToken(string pipeName)
    {
        if (!pipeName.StartsWith(RenderProtocol.AdditionalPipePrefix, StringComparison.Ordinal))
            throw new ArgumentException("A token is required for a custom pipe name.");
        var token = pipeName[RenderProtocol.AdditionalPipePrefix.Length..];
        foreach (var suffix in new[] { RenderProtocol.EditingPipeSuffix, RenderProtocol.RenderingPipeSuffix })
            if (token.EndsWith(suffix, StringComparison.Ordinal)) token = token[..^suffix.Length];
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new ArgumentException("The pipe name does not contain a valid pipe token; pass -Token.");
        return token;
    }

    private async Task<RpcEndpoints> RequestEndpointsAsync()
    {
        if (ParameterSetName == "Persistent")
        {
            var editing = await RequestPersistentAsync(ExecutablePath, ClientId, GetUnresolvedProviderPathFromPSPath(PrivateKey),
                "editing", PersistentRequestDirectory is null ? null : GetUnresolvedProviderPathFromPSPath(PersistentRequestDirectory),
                TimeoutSeconds, Cancellation.Token).ConfigureAwait(false);
            var rendering = await RequestPersistentAsync(ExecutablePath, ClientId, GetUnresolvedProviderPathFromPSPath(PrivateKey),
                "rendering", PersistentRequestDirectory is null ? null : GetUnresolvedProviderPathFromPSPath(PersistentRequestDirectory),
                TimeoutSeconds, Cancellation.Token).ConfigureAwait(false);
            return FromConnections(editing, rendering, ClientId.ToString("D"), ExecutablePath);
        }
        var oneTime = await RequestCoreAsync(ExecutablePath,
        [
            "rpc_request",
            "--wait",
            $"--timeout={TimeoutSeconds}",
            $"--name={Name}",
            $"--author={Author}",
            $"--purpose={Purpose}",
            .. AddSID.Select(sid => $"--addSID={sid}"),
        ], RequestDirectory is null ? null : GetUnresolvedProviderPathFromPSPath(RequestDirectory), Cancellation.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(oneTime.EditingPipeName))
            throw new NotSupportedException("The RPC authorization did not create an editing channel. Update projectFrameCut and retry.");
        return new(oneTime.EditingPipeName, oneTime.Token, oneTime.RenderingPipeName, oneTime.Token,
            oneTime.ClientId == Guid.Empty ? $"powershell-{Guid.NewGuid():N}" : oneTime.ClientId.ToString("D"), ExecutablePath);
    }

    private static RpcEndpoints FromConnections(ExternalRpcConnection editing, ExternalRpcConnection rendering, string clientId, string executablePath)
    {
        var editingPipe = string.IsNullOrWhiteSpace(editing.EditingPipeName) ? editing.PipeName : editing.EditingPipeName;
        var renderingPipe = string.IsNullOrWhiteSpace(rendering.RenderingPipeName) ? rendering.PipeName : rendering.RenderingPipeName;
        return new(editingPipe, editing.Token, renderingPipe, rendering.Token, clientId, executablePath);
    }

    internal static Task<ExternalRpcConnection> RequestPersistentAsync(string executablePath, Guid clientId, string privateKey,
        string service, string? requestDirectory, int timeoutSeconds, CancellationToken cancellationToken) => RequestCoreAsync(executablePath,
        [
            "rpc_request",
            "--wait",
            $"--timeout={timeoutSeconds}",
            $"--clientId={clientId:D}",
            $"--service={service}",
            $"--privateKey={privateKey}"
        ], requestDirectory, cancellationToken);

    private static async Task<ExternalRpcConnection> RequestCoreAsync(string executablePath, string[] cmdline,
        string? requestDirectory, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in cmdline) start.ArgumentList.Add(arg);
        if (requestDirectory is not null) start.ArgumentList.Add($"--requestDir={requestDirectory}");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pjfc.");
        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
        });
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var standardOutput = await output.ConfigureAwait(false);
        var standardError = await error.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"RPC authorization failed ({process.ExitCode}): {standardError}");
        return JsonSerializer.Deserialize<RPCAuthResponse>(standardError, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.connection
            ?? throw new InvalidOperationException($"Empty RPC connection response. Output: {standardOutput}");
    }

    private class RPCAuthResponse
    {
        public string status { get; set; } = "";
        public ExternalRpcConnection connection { get; set; } = new();
    }
}

[Cmdlet(VerbsCommunications.Connect, "ProjectFrameCutPersistent")]
public sealed class ConnectProjectFrameCutPersistentCommand : CancellableCmdlet
{
    [Parameter(Mandatory = true)] public Guid ClientId { get; set; }
    [Parameter(Mandatory = true)] public string PrivateKey { get; set; } = "";
    [Parameter] public string ExecutablePath { get; set; } = "pjfc";
    [Parameter] public string? RequestDirectory { get; set; }
    [Parameter][ValidateRange(5, 3600)] public int TimeoutSeconds { get; set; } = 300;

    protected override void ProcessRecord()
    {
        try
        {
            Cancellation.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            var editing = ConnectProjectFrameCutCommand.RequestPersistentAsync(ExecutablePath, ClientId,
                GetUnresolvedProviderPathFromPSPath(PrivateKey), "editing",
                RequestDirectory is null ? null : GetUnresolvedProviderPathFromPSPath(RequestDirectory),
                TimeoutSeconds, Cancellation.Token).GetAwaiter().GetResult();
            var rendering = ConnectProjectFrameCutCommand.RequestPersistentAsync(ExecutablePath, ClientId,
                GetUnresolvedProviderPathFromPSPath(PrivateKey), "rendering",
                RequestDirectory is null ? null : GetUnresolvedProviderPathFromPSPath(RequestDirectory),
                TimeoutSeconds, Cancellation.Token).GetAwaiter().GetResult();
            var editingPipe = string.IsNullOrWhiteSpace(editing.EditingPipeName) ? editing.PipeName : editing.EditingPipeName;
            var renderingPipe = string.IsNullOrWhiteSpace(rendering.RenderingPipeName) ? rendering.PipeName : rendering.RenderingPipeName;
            var sessionId = Connection.Open(new(editingPipe, editing.Token, renderingPipe, rendering.Token, ClientId.ToString("D"), ExecutablePath),
                Cancellation.Token).SessionId;
            WriteVerbose($"Connected persistent client {ClientId:D} to editing session {sessionId}.");
            WriteObject(new PSObject(new { SessionId = sessionId, ClientId, Connected = true }));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommunications.Disconnect, "ProjectFrameCut")]
public sealed class DisconnectProjectFrameCutCommand : PSCmdlet
{
    protected override void ProcessRecord() => Connection.Disconnect();
}

public sealed class ModuleLifecycle : IModuleAssemblyCleanup
{
    public void OnRemove(PSModuleInfo module) => Connection.Disconnect();
}
