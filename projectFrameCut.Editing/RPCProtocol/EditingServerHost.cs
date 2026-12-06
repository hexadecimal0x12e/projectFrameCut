using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public sealed class EditingServerHost : IAsyncDisposable
{
    private readonly ProjectStateService _state;
    private readonly EditingBackendService _gui;
    private readonly EditingBackendService _render;

    public EditingServerHost(string? root = null, string? userDataRoot = null, IEffectEditingRuntime? effects = null,
        ProjectOpenLock? hostLock = null, bool restrictedFiles = false, string? globalAssetsDatabasePath = null)
    {
        var filePayloads = new FilePayloadProviderRegistry();
        var assets = new AssetLibraryService(userDataRoot, effects as IAssetMediaRuntime, globalAssetsDatabasePath, filePayloads);
        var templates = new TemplateLibraryService(userDataRoot);
        var textStyles = new TextStyleLibraryService(userDataRoot);
        _state = new(root is null ? null : ProjectOpenLock.Canonicalize(root), assets, hostLock, restrictedFiles);
        _gui = new(_state, assets, templates, textStyles, readOnlyEndpoint: false, effects, filePayloads);
        _render = new(_state, assets, templates, textStyles, readOnlyEndpoint: true, effectRuntime: null, filePayloads: filePayloads);
    }

    public EditingClient ConnectGui(string clientId = "editing-gui")
        => new(new DirectRenderTransport(_gui, _gui), clientId);
    public EditingClient ConnectRender(string clientId = "editing-render")
        => new(new DirectRenderTransport(_render), clientId);

    /// <summary>
    /// Full read/write editing dispatcher. Hosts the editing RPC endpoint.
    /// </summary>
    public IRpcDispatcher GuiDispatcher => _gui;

    /// <summary>
    /// Read-only editing dispatcher used by render backends to resolve project state.
    /// </summary>
    public IRpcDispatcher RenderDispatcher => _render;

    public async Task RunAsync(EditingPipeEndpoint gui, EditingPipeEndpoint render, string? parentPid,
        CancellationToken cancellationToken, Uri? http = null, string? httpToken = null, bool readOnlyRenderPipe = false)
    {
        if (gui.PipeName == render.PipeName || gui.Token == render.Token)
            throw new ArgumentException("Editing endpoints require distinct pipe names and tokens.");
        if (http is not null && (httpToken ?? gui.Token) == render.Token)
            throw new ArgumentException("The editing HTTP endpoint requires a write token.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        List<Task> listeners =
        [
            ListenAsync(gui, _gui, parentPid, lifetime.Token, stopOnDisconnect: !string.IsNullOrWhiteSpace(parentPid)),
            // The render worker endpoint is trusted (random token, local pipe).
            // It is also used by the render worker's HTTP server to forward the
            // editing endpoint, so it must accept the full editing surface.
            ListenAsync(render, readOnlyRenderPipe ? _render : _gui, parentPid, lifetime.Token)
        ];
        if (http is not null) listeners.Add(new HttpRpcServer(_gui).RunAsync(http, httpToken ?? gui.Token, lifetime.Token));
        try
        {
            var completed = await Task.WhenAny(listeners).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(listeners).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    public Task ListenForRenderAsync(EditingPipeEndpoint endpoint, CancellationToken ct)
        => ListenAsync(endpoint, _gui, null, ct);

    private static Task ListenAsync(EditingPipeEndpoint endpoint, IRpcDispatcher dispatcher, string? parentPid, CancellationToken ct, bool stopOnDisconnect = false)
        => endpoint.UnixSocket
            ? new UnixSocketRenderServer(dispatcher).RunAsync(endpoint.PipeName, endpoint.Token, ct)
            : new NamedPipeRpcServer(dispatcher, (ex, message) => Logger.Log(ex, message))
                .ListenAsync(endpoint.PipeName, endpoint.Token, parentPid, ct, stopOnDisconnect);

    public async ValueTask DisposeAsync()
    {
        await _state.Gate.WaitAsync().ConfigureAwait(false);
        try { _state.Close(); _state.ClearGlobalAssetUploads(); }
        finally { _state.Gate.Release(); }
    }
}
