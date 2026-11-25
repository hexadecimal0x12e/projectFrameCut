using projectFrameCut.Editing;
using projectFrameCut.Rpc;
using System.Text.Json;
using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut.Services;

/// <summary>
/// Owns a remote projectFrameCut session. Project state (open/save/history)
/// travels through the editing RPC endpoint, while previews and renders use the
/// render RPC endpoint.
/// </summary>
internal sealed class RemoteProjectSession : IAsyncDisposable
{
    private readonly EditingClient _editing;
    private readonly IRenderClient _render;
    private readonly HttpRenderClientTransport _renderTransport;
    private readonly Func<RenderArtifact, string, CancellationToken, Task<string>> _artifactResolver;
    private bool _closed;

    private RemoteProjectSession(
        EditingClient editing,
        IRenderClient render,
        HttpRenderClientTransport renderTransport,
        EditingProjectState state,
        Func<RenderArtifact, string, CancellationToken, Task<string>> artifactResolver)
    {
        _editing = editing;
        _render = render;
        _renderTransport = renderTransport;
        _artifactResolver = artifactResolver;
        State = state;
    }

    public EditingClient Editing => _editing;
    public IRenderClient Client => _render;
    public EditingProjectState State { get; private set; }
    public EditingRevision Revision => State.Version;
    public string ProjectRoot => State.ProjectRoot;
    public ProjectJSONStructure Project => Deserialize<ProjectJSONStructure>(State.ProjectJson);
    public DraftStructureJSON Draft => Deserialize<DraftStructureJSON>(State.TimelineJson);
    public List<AssetItem> Assets => Deserialize<List<AssetItem>>(State.AssetsJson);

    public static async Task<RemoteProjectSession> OpenAsync(
        Uri serverUri,
        string token,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverUri);
        string effectiveClientId = string.IsNullOrWhiteSpace(clientId) ? $"remote-editor-{Guid.NewGuid():N}" : clientId;
        string baseUri = serverUri.AbsoluteUri.TrimEnd('/');
        var editingTransport = new HttpRenderClientTransport(new Uri(baseUri + "/editing"), token, effectiveClientId);
        var editing = new EditingClient(editingTransport, effectiveClientId);
        var renderTransport = new HttpRenderClientTransport(new Uri(baseUri + "/render"), token, effectiveClientId);
        var render = new RenderClient(renderTransport, effectiveClientId);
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
            return new RemoteProjectSession(editing, render, renderTransport, state,
                (artifact, localProjectRoot, ct) => DownloadArtifactAsync(renderTransport, artifact, localProjectRoot, ct));
        }
        catch
        {
            await render.DisposeAsync().ConfigureAwait(false);
            await editing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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

    private static async Task<string> DownloadArtifactAsync(
        HttpRenderClientTransport transport,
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

        byte[] content = await transport.DownloadArtifactAsync(
            new ArtifactRequest { SessionId = artifact.SessionId, ArtifactId = artifact.ArtifactId },
            cancellationToken).ConfigureAwait(false);
        if (artifact.Size >= 0 && content.LongLength != artifact.Size)
            throw new InvalidDataException($"Remote artifact size mismatch for '{artifact.ProjectRelativePath}'.");
        if (!string.IsNullOrWhiteSpace(artifact.ContentHash) &&
            !string.Equals(Convert.ToHexString(SHA256.HashData(content)), artifact.ContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Remote artifact hash mismatch for '{artifact.ProjectRelativePath}'.");

        string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(localPath)}.download-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, content, cancellationToken).ConfigureAwait(false);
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
        if (_closed) return;
        _closed = true;
        // The project on the server is owned by the server process (it may have
        // been preloaded with --projectRoot and be shared by later clients), so
        // detaching a remote client must not unload it. The render session is
        // closed by the page before this method runs.
        await _render.DisposeAsync().ConfigureAwait(false);
        await _editing.DisposeAsync().ConfigureAwait(false);
        _ = cancellationToken;
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private void ThrowIfClosed()
    {
        if (_closed) throw new ObjectDisposedException(nameof(RemoteProjectSession));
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
