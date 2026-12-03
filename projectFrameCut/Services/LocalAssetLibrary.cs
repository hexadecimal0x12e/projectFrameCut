using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

internal static class LocalAssetLibrary
{
    private static readonly Lazy<EditingServerHost> Host = new(() =>
        new(userDataRoot: MauiProgram.DataPath, effects: EditingEffectRuntime.Instance));
    private static readonly Lazy<EditingClient> DirectClient = new(() => Host.Value.ConnectGui("local-assets"));
    private static IReadOnlyDictionary<string, AssetItem> _snapshot = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Options = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static readonly ConcurrentDictionary<string, byte> PendingThumbnails = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim ThumbnailGate = new(1, 1);

    internal static EditingClient Client => DirectClient.Value;
    internal static IReadOnlyDictionary<string, AssetItem> Snapshot => Volatile.Read(ref _snapshot);

    internal static async Task<IReadOnlyDictionary<string, AssetItem>> RefreshAsync(EditingClient? client = null, CancellationToken ct = default)
    {
        var assets = ToIndex(await ListAsync(client ?? Client, project: false, ct).ConfigureAwait(false));
        Volatile.Write(ref _snapshot, assets);
        return assets;
    }

    internal static Task<List<AssetItem>> ListAsync(EditingClient client, bool project, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            var data = await client.ManageAssetsAsync(new() { Operation = AssetLibraryOperation.List, Project = project }, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<AssetItem>>(data.Json, Options) ?? [];
        }, ct);

    internal static Dictionary<string, AssetItem> ToIndex(IEnumerable<AssetItem> assets)
        => assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId)).DistinctBy(a => a.AssetId)
            .ToDictionary(a => a.AssetId!, StringComparer.Ordinal);

    internal static AssetItem Decode(AssetLibraryResponse response) => JsonSerializer.Deserialize<AssetItem>(response.Json, Options)
        ?? throw new InvalidDataException("The editing service returned no asset.");

    internal static Task<AssetLibraryResponse> ManageAsync(EditingClient client, AssetLibraryRequest request, CancellationToken ct = default)
        => Task.Run(async () => await client.ManageAssetsAsync(request, ct).ConfigureAwait(false), ct);

    internal static async Task<(int Success, int Failed)> RegenerateThumbnailsAsync(IProgress<(int Completed, int Total)> progress)
    {
        var client = Client;
        var items = await ListAsync(client, project: false).ConfigureAwait(false);
        int success = 0, failed = 0;
        foreach (var asset in items)
        {
            try
            {
                await ManageAsync(client, new() { Operation = AssetLibraryOperation.RegenerateThumbnail, AssetId = asset.AssetId! }).ConfigureAwait(false);
                success++;
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Regenerate thumbnail for '{asset.Name}'");
                failed++;
            }
            progress.Report((success + failed, items.Count));
        }
        await RefreshAsync(client).ConfigureAwait(false);
        return (success, failed);
    }

    internal static async Task BuildTimelineThumbnailsAsync(AssetItem asset)
    {
        if (asset.AssetType != AssetType.Video || asset.isInfiniteLength || asset.AssetId is not { } id) return;
        if (!PendingThumbnails.TryAdd(id, 0)) return;
        await ThumbnailGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var client = Host.Value.ConnectGui("asset-thumbnails");
            await ManageAsync(client, new() { Operation = AssetLibraryOperation.BuildTimelineThumbnails, AssetId = id }).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.Log(ex, $"Build timeline thumbnails for '{asset.Name}'"); }
        finally
        {
            PendingThumbnails.TryRemove(id, out _);
            ThumbnailGate.Release();
        }
    }
}
