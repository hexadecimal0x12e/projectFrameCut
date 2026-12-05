using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;


namespace projectFrameCut.Services;

/// <summary>
/// Owns the render RPC backend bound to the currently open project. The backend
/// is started (and, when the project root changes, replaced) on demand, and is
/// disposed when the project closes so a long-running render process cannot leak
/// memory across projects.
/// </summary>
internal static class RenderRpcBootstrap
{
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim StartGate = new(1, 1);
    private static RenderServerProcessManager? _manager;
#if ANDROID
    private static readonly Dictionary<Guid, RenderServerProcessManager> DetachedShellExports = [];
#endif

    public static bool SupportsCliRenderProcess => RenderServerProcessManager.SupportsCliRenderProcess;
    public static Task? WorkerExitTask
    {
        get { lock (Gate) return _manager?.WorkerExitTask; }
    }

    public static Guid? ActiveCliRenderJobId
    {
        get
        {
            lock (Gate) return _manager?.JobId;
        }
    }

    public static string? ActiveCliPreviewPath
    {
        get
        {
            lock (Gate) return _manager?.CliPreviewPath;
        }
    }

    /// <summary>
    /// The render RPC client of the backend currently bound to an open project.
    /// Call <see cref="Initialize"/> first so the backend is bound to
    /// the project root you operate on.
    /// </summary>
    public static IRenderClient Client
    {
        get
        {
            lock (Gate)
            {
                return _manager?.Client
                    ?? throw new InvalidOperationException(
                        "The render RPC backend has not been initialized. Open a project or start a render first.");
            }
        }
    }

    /// <summary>
    /// Ensures the render RPC backend for <paramref name="projectRoot"/> is running.
    /// Normal workers are parent-bound; independent workers are reserved for an
    /// explicitly requested background render.
    /// Opening a different project tears down the previous backend first, so each
    /// project owns a dedicated render process that is stopped when the project
    /// closes (see <see cref="DisposeAsync"/>).
    /// </summary>
    public static void Initialize(string? projectRoot = null, bool independentWorker = false, string? projectName = null, CancellationToken cancellationToken = default, bool useEditing = false)
    {
        StartGate.Wait(cancellationToken);
        try
        {
            RenderServerProcessManager? old;
            lock (Gate)
            {
                old = _manager;
                if (old is not null && SameProjectRoot(old.ProjectRoot, projectRoot)
                    && old.IsIndependentWorker == independentWorker && old.UsesEditing == useEditing) return;
                _manager = null;
            }
            DisposeManagerCore(old);
            var manager = new RenderServerProcessManager("projectFrameCut-integrated-editor");
            try
            {
                manager.Start(projectRoot, independentWorker, projectName, cancellationToken, useEditing);
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate) _manager = manager;
            }
            catch
            {
                try { manager.ForceStopAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                throw;
            }
        }
        finally { StartGate.Release(); }
    }

    /// <summary>
    /// Force-stops the backend currently owned by the editor and starts a fresh
    /// one for the same project. The caller must reopen its project session after
    /// this method returns.
    /// </summary>
    public static bool Restart(string? projectRoot, string? projectName, IRenderClient? expectedClient, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        StartGate.Wait(cancellationToken);
        try
        {
            RenderServerProcessManager? old;
            lock (Gate)
            {
                TryGetClient(out var currentClient);
                old = _manager;
                if (!ReferenceEquals(currentClient, expectedClient)
                    || (old is not null && (old.IsIndependentWorker || !SameProjectRoot(old.ProjectRoot, projectRoot))))
                    return false;
                _manager = null;
            }
            if (old is not null)
            {
                try
                {
                    old.ForceStopAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log(ex, "Force-stop the render RPC backend");
                }
            }

            var manager = new RenderServerProcessManager("projectFrameCut-integrated-editor");
            try
            {
                manager.Start(projectRoot, projectName: projectName, cancellationToken: cancellationToken, useEditing: old?.UsesEditing ?? (EditingRpcBootstrap.ForProject(projectRoot) is not null));
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate) _manager = manager;
                return true;
            }
            catch
            {
                try { manager.ForceStopAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                throw;
            }
        }
        finally { StartGate.Release(); }
    }

#if WINDOWS && DEBUG
    internal static void CaptureThreadStacksBeforeRestart()
    {
        lock (Gate)
            _manager?.CaptureThreadStacksBeforeRestart();
    }
#endif

    public static bool TryGetClient(out IRenderClient? client)
    {
        lock (Gate)
        {
            try
            {
                client = _manager?.Client;
                return client is not null;
            }
            catch
            {
                client = null;
                return false;
            }
        }
    }

    internal static bool TryGetEditorWorker(out IRenderClient? client, out Task? exited)
    {
        lock (Gate)
        {
            exited = _manager?.WorkerExitTask;
            client = exited is null ? null : _manager!.Client;
            return client is not null;
        }
    }

    public static Guid StartCliRender(CliRenderProcessOptions options, CancellationToken cancellationToken = default)
    {
        StartGate.Wait(cancellationToken);
        try
        {
            RenderServerProcessManager? old;
            lock (Gate)
            {
                old = _manager;
                _manager = null;
            }
            DisposeManagerCore(old);
            var manager = new RenderServerProcessManager("projectFrameCut-render-page");
            try
            {
                manager.StartCliRender(options, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var jobId = manager.JobId ?? throw new InvalidOperationException("The CLI renderer did not create a job ID.");
                lock (Gate) _manager = manager;
                return jobId;
            }
            catch
            {
                try { manager.ForceStopAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception ex) { Log(ex, "clean up failed CLI render startup"); }
                throw;
            }
        }
        finally { StartGate.Release(); }
    }

    public static async Task CancelCliRenderAsync(Guid jobId)
    {
        RenderServerProcessManager? manager;
        lock (Gate) manager = _manager;
        if (manager is null) return;

        await manager.CancelCliRenderAsync(jobId).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches the UI from an independent CLI worker without cancelling it.
    /// The worker remains available for the next application instance.
    /// </summary>
    public static void DetachActiveCliRender()
    {
        lock (Gate)
        {
            if (_manager?.JobId is not Guid) return;
#if ANDROID
            if (_manager.IsShellExport && _manager.ShellExportExit is { } exit)
            {
                var job = _manager.JobId.Value;
                DetachedShellExports[job] = _manager;
                _ = ReapDetachedShellExportAsync(job, _manager, exit);
            }
#endif
            _manager = null;
        }
    }

    public static bool TryReconnectCliRender(string? projectRoot, out Guid jobId)
    {
        jobId = Guid.Empty;
        if (!StartGate.Wait(0)) return false;
        try
        {
            lock (Gate)
            {
                if (_manager?.JobId is Guid active && (projectRoot is null || SameProjectRoot(_manager.ProjectRoot, projectRoot)))
                {
                    jobId = active;
                    return true;
                }
                var old = _manager;
                _manager = null;
                DisposeManagerCore(old);
#if ANDROID
                foreach (var entry in DetachedShellExports.Reverse())
                {
                    if (entry.Value.ShellExportExit?.IsCompleted != false ||
                        (projectRoot is not null && !SameProjectRoot(entry.Value.ProjectRoot, projectRoot))) continue;
                    DetachedShellExports.Remove(entry.Key);
                    _manager = entry.Value;
                    jobId = entry.Key;
                    return true;
                }
#endif
                var manager = new RenderServerProcessManager("projectFrameCut-render-page");
                if (!manager.TryReconnectCliRender(projectRoot))
                {
                    manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    return false;
                }
                _manager = manager;
                jobId = manager.JobId!.Value;
                return true;
            }
        }
        finally { StartGate.Release(); }
    }

#if ANDROID
    private static async Task ReapDetachedShellExportAsync(Guid job, RenderServerProcessManager manager, Task exit)
    {
        try
        {
            await exit.ConfigureAwait(false);
            lock (Gate)
            {
                if (!DetachedShellExports.TryGetValue(job, out var detached) || !ReferenceEquals(detached, manager)) return;
                DetachedShellExports.Remove(job);
            }
            await manager.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Log(ex, "release the detached Android shell render worker"); }
    }
#endif

    private static void DisposeManagerCore(RenderServerProcessManager? old)
    {
        if (old is null) return;
        try { old.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) { Log(ex, "Dispose the previous render process"); }
    }

    public static async ValueTask DisposeAsync()
    {
        await StartGate.WaitAsync().ConfigureAwait(false);
        try
        {
            RenderServerProcessManager? manager;
            lock (Gate)
            {
                manager = _manager;
                _manager = null;
            }
            if (manager is not null) await manager.DisposeAsync().ConfigureAwait(false);
        }
        finally { StartGate.Release(); }
    }

    internal static async Task<RenderJob?> TryGetJobForNotificationAsync(Guid jobId, string? projectRoot)
    {
        var client = TryGetNotificationClient(projectRoot);
        if (client is null) return null;
        try { return await client.GetJobStatusAsync(jobId).ConfigureAwait(false); }
        catch { return null; }
    }

    internal static async Task<RenderJob?> TryCancelJobFromNotificationAsync(Guid jobId, string? projectRoot)
    {
        var client = TryGetNotificationClient(projectRoot);
        if (client is null) return null;
        try { return await client.CancelJobAsync(jobId).ConfigureAwait(false); }
        catch { return null; }
    }

    private static IRenderClient? TryGetNotificationClient(string? projectRoot)
    {
        lock (Gate)
        {
            if (_manager is null && !string.IsNullOrWhiteSpace(projectRoot))
            {
                if (!StartGate.Wait(0)) return null;
                try
                {
                    var manager = new RenderServerProcessManager("projectFrameCut-notification");
                    if (manager.TryReconnectCliRender(projectRoot))
                        _manager = manager;
                    else
                        DisposeManagerCore(manager);
                }
                finally { StartGate.Release(); }
            }
            return _manager?.Client;
        }
    }

    private static bool SameProjectRoot(string? current, string? requested)
    {
        if (string.IsNullOrWhiteSpace(current) && string.IsNullOrWhiteSpace(requested)) return true;
        if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(requested)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string currentRoot = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string requestedRoot = Path.GetFullPath(requested).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(currentRoot, requestedRoot, comparison);
    }

    public static string ResolveArtifactPath(string projectRoot, RenderArtifact artifact)
        => ProjectCachePaths.ResolvePath(projectRoot, artifact.ProjectRelativePath);
}
