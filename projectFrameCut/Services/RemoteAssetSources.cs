#if !HEADLESS
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Services;

internal sealed class RemoteAssetEndpoint(IProjectServerConnection server, string route, string? token = null,
    string? projectId = null, IEnumerable<string>? legacyCacheKeys = null, bool project = false, EditingClient? sharedClient = null)
{
    internal static RemoteAssetEndpoint Global(IProjectServerConnection server, Guid? sourceId = null)
    {
        var keys = server.Addresses.Select(uri => uri.AbsoluteUri);
        if (sourceId is { } source) keys = keys.Prepend(source.ToString("N"));
        if (server.Manifest is { } manifest) keys = keys.Prepend(manifest.ServerId.ToString("N"));
        return new(server, "assets", legacyCacheKeys: keys);
    }

    internal bool UsesLocalSources => server.UsesLocalFilesystem;

    internal EditingClient Connect()
    {
        string clientId = $"assets-{Guid.NewGuid():N}";
        return new(server.Connect(route, clientId, token), clientId);
    }

    internal async Task<string> ResolveAsync(string id, bool thumbnail = false, CancellationToken ct = default,
        IProgress<AssetTransferProgress>? progress = null)
    {
        if (UsesLocalSources)
        {
            EditingClient? owned = sharedClient is null ? Connect() : null;
            try
            {
                var client = sharedClient ?? owned!;
                var response = await client.ManageAssetsAsync(new()
                {
                    Operation = AssetLibraryOperation.Get,
                    Project = project,
                    AssetId = id,
                }, ct).ConfigureAwait(false);
                var asset = LocalAssetLibrary.Decode(response);
                var path = thumbnail && !string.IsNullOrWhiteSpace(asset.ThumbnailPath) ? asset.ThumbnailPath : asset.Path;
                return string.IsNullOrWhiteSpace(path)
                    ? throw new FileNotFoundException($"Asset '{id}' has no local file.", id)
                    : path;
            }
            finally
            {
                if (owned is not null) await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
        var cache = new RemoteAssetCache(MauiProgram.DataPath);
        var serverId = server.CacheServerId;
        if (server is not RemoteServerConnection http)
            throw new NotSupportedException("The asset server does not support downloads.");
        try
        {
            return await http.SendAsync((address, cancellation) => cache.DownloadAsync(new Uri(address, route),
                token ?? server.Token, serverId, id, thumbnail, cancellation, progress, projectId, legacyCacheKeys), replayable: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && RemoteServerConnection.IsTransient(ex))
        {
            if (cache.FindCompleted(serverId, id, thumbnail, projectId, legacyCacheKeys) is { } cached) return cached;
            throw;
        }
    }

    internal async Task<List<AssetItem>> ListAsync(bool project = false, CancellationToken ct = default)
    {
        if (sharedClient is not null)
            return await LocalAssetLibrary.ListAsync(sharedClient, project, ct).ConfigureAwait(false);
        await using var client = Connect();
        return await LocalAssetLibrary.ListAsync(client, project, ct).ConfigureAwait(false);
    }
}

internal static class RemoteAssetSources
{
    internal static async Task<RemoteAssetEndpoint> ConnectAsync(RemoteSource source, CancellationToken ct = default)
    {
        var server = await RemoteSources.ConnectAsync(source, ct).ConfigureAwait(false);
        return RemoteAssetEndpoint.Global(server, source.Id);
    }

    internal static async Task<string> ResolveAsync(RemoteAssetReference source, CancellationToken ct = default,
        IProgress<AssetTransferProgress>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var cache = new RemoteAssetCache(MauiProgram.DataPath);
        if (RemoteSources.Read().Find(item => item.Id == source.SourceId || item.ServerId == source.SourceId) is { } config)
        {
            RemoteAssetEndpoint endpoint;
            try { endpoint = await ConnectAsync(config, ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested && RemoteServerConnection.IsTransient(ex))
            {
                if ((cache.FindCompleted(config.CacheServerId, source.AssetId) ?? cache.FindCompleted(source)) is { } cached) return cached;
                throw;
            }
            return await endpoint.ResolveAsync(source.AssetId, ct: ct, progress: progress).ConfigureAwait(false);
        }
        return cache.FindCompleted(source) ?? throw new InvalidOperationException($"{Localized.AssetPage_Source} ({source.SourceId:D})");
    }

    internal static async Task<IReadOnlyDictionary<RemoteAssetReference, string>> ResolveForAssetsAsync(IEnumerable<AssetItem> assets, CancellationToken ct)
    {
        var references = assets.Select(asset => asset.RemoteSource).OfType<RemoteAssetReference>().Distinct();
        var files = new System.Collections.Concurrent.ConcurrentDictionary<RemoteAssetReference, string>();
        await Parallel.ForEachAsync(references, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (reference, token) => { files[reference] = await ResolveAsync(reference, token); });
        return files;
    }
}
#endif
