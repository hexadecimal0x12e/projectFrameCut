using projectFrameCut.Editing;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut.Services;

internal static class EditingRpcBootstrap
{
    public const string HistoryCacheSizeSettingKey = "editing_HistoryMemoryCacheSize";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile EditingServerProcessManager? _manager;

    public static event Action<HistoryMigrationStatus>? HistoryMigrationProgress;

    public static EditingClient Client => _manager?.Client ?? throw new InvalidOperationException("No editing project is open.");
    public static bool HasActiveClient => _manager is not null;

    public static int ReadConfiguredHistoryCacheCapacity()
    {
        var raw = SettingsManager.GetSetting(HistoryCacheSizeSettingKey, ProjectHistoryStore.DefaultMemorySnapshotCacheCapacity.ToString());
        return int.TryParse(raw, out var value)
            ? Math.Clamp(value, 0, ProjectHistoryStore.MaxMemorySnapshotCacheCapacity)
            : ProjectHistoryStore.DefaultMemorySnapshotCacheCapacity;
    }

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
                var deferMigration = !readOnly && HistoryMigrationProgress is not null;
                var cacheCapacity = ReadConfiguredHistoryCacheCapacity();
                var opened = await manager.Client.OpenProjectAsync(new()
                {
                    ProjectRoot = manager.ProjectRoot,
                    ReadOnly = readOnly,
                    DeferHistoryMigration = deferMigration,
                    HistoryMemoryCacheCapacity = cacheCapacity
                }, ct).ConfigureAwait(false);

                if (opened.NeedsHistoryMigration && deferMigration)
                {
                    var status = await manager.Client.StartHistoryMigrationAsync(ct).ConfigureAwait(false);
                    HistoryMigrationProgress?.Invoke(status);
                    try
                    {
                        while (status.IsRunning)
                        {
                            await Task.Delay(100, ct).ConfigureAwait(false);
                            status = await manager.Client.GetHistoryMigrationStatusAsync(ct).ConfigureAwait(false);
                            HistoryMigrationProgress?.Invoke(status);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        try { await manager.Client.CancelHistoryMigrationAsync(CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                        throw;
                    }
                    if (string.Equals(status.Phase, "failed", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(status.ErrorMessage) ? "Project history migration failed." : status.ErrorMessage);
                    if (string.Equals(status.Phase, "canceled", StringComparison.OrdinalIgnoreCase))
                        throw new OperationCanceledException("Project history migration was canceled.");

                    opened = await manager.Client.OpenProjectAsync(new()
                    {
                        ProjectRoot = manager.ProjectRoot,
                        ReadOnly = readOnly,
                        DeferHistoryMigration = false,
                        HistoryMemoryCacheCapacity = cacheCapacity
                    }, ct).ConfigureAwait(false);
                }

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
