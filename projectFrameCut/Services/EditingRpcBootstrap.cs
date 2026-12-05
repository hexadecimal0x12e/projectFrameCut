using projectFrameCut.Editing;

namespace projectFrameCut.Services;

internal static class EditingRpcBootstrap
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile EditingServerProcessManager? _manager;

    public static EditingClient Client => _manager?.Client ?? throw new InvalidOperationException("No editing project is open.");

    public static EditingServerProcessManager? ForProject(string? root)
    {
        var current = _manager;
        if (root is null || current is null) return null;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(current.ProjectRoot, root, comparison)) return current;
        return string.Equals(current.ProjectRoot, ProjectOpenLock.Canonicalize(root), comparison) ? current : null;
    }

    public static async Task<OpenEditingProjectResponse> OpenAsync(string root, bool readOnly, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_manager is not null)
            {
                await RenderRpcBootstrap.DisposeAsync().ConfigureAwait(false);
                await DisposeCoreAsync().ConfigureAwait(false);
            }
            var manager = new EditingServerProcessManager(root);
            try
            {
                await manager.StartAsync(ct).ConfigureAwait(false);
                var opened = await manager.Client.OpenProjectAsync(new() { ProjectRoot = manager.ProjectRoot, ReadOnly = readOnly }, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                _manager = manager;
                return opened;
            }
            catch
            {
                await manager.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    public static async ValueTask DisposeAsync(string? root = null)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (root is null || ForProject(root) is not null) await DisposeCoreAsync().ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private static async ValueTask DisposeCoreAsync()
    {
        var old = _manager;
        _manager = null;
        if (old is not null) await old.DisposeAsync().ConfigureAwait(false);
    }
}
